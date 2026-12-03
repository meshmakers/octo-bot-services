using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Backend.Jobs.Commands;
using Meshmakers.Octo.Backend.Jobs.Jobs;
using Meshmakers.Octo.Common.DistributionEventHub.Payloads;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.ServiceClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meshmakers.Octo.Backend.Jobs.IntegrationTests;

/// <summary>
///     AB#10499 (closure condition of AB#10489): the bot's ImportRt job, with the real engine on MongoDB and a
///     tenant without any data-policy rule, never overwrites an entity stored as another type. <c>ExportTest/Country</c>
///     and <c>ExportTest/Continent</c> share the collection of their root <c>Location</c>; an import file that names
///     <c>Country</c> with the rtId of a stored <c>Continent</c> fails the job and leaves the Continent as it was, for a
///     role-less client as for a caller with roles. The same file with a new rtId is imported (control).
/// </summary>
[NotInParallel]
public class ImportRtStoredTypeJobTests
{
    private const string Key = "rt-import-10499";
    private static readonly RtCkId<CkTypeId> Continent = new("ExportTest/Continent");
    private static readonly RtCkId<CkTypeId> Country = new("ExportTest/Country");

    private static string File(OctoObjectId rtId, string ckTypeId, string name) => $"""
        $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
        dependencies:
          - ExportTest
        entities:
          - rtId: {rtId}
            ckTypeId: {ckTypeId}
            attributes:
              - id: ExportTest/Name
                value: {name}
        """;

    private static async Task<ITenantRepository> RepositoryAsync(ExportEngineFixture fixture)
    {
        var repository = await fixture.SystemContext.FindTenantRepositoryAsync(fixture.TenantId);
        var cache = fixture.Provider.GetRequiredService<ICkCacheService>();
        if (!cache.IsTenantLoaded(fixture.TenantId))
        {
            await repository.LoadCacheForTenantAsync(cache);
        }

        return repository;
    }

    private static async Task<OctoObjectId> StoreContinentAsync(ExportEngineFixture fixture)
    {
        var repository = await RepositoryAsync(fixture);
        var rtId = OctoObjectId.GenerateNewId();
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        await repository.ApplyChangesAsync(session,
            [EntityUpdateInfo<RtEntity>.CreateInsert(new RtEntity(Continent, rtId,
                new Dictionary<string, object?> { ["Name"] = "Europe-10499" }))], new OperationResult());
        await session.CommitTransactionAsync();
        return rtId;
    }

    private static ImportModelJob Job(ExportEngineFixture fixture, string yaml)
    {
        var cacheService = Substitute.For<IDistributedCacheService>();
        cacheService.GetCacheStreamByIdAsync(fixture.TenantId, Key).Returns(_ => new CacheStream
        {
            Stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(yaml)),
            ContentType = MimeTypes.MimeTypeYaml, FileName = "rt.yaml"
        });
        return new ImportModelJob(NullLogger<ImportModelJob>.Instance, fixture.SystemContext, cacheService,
            Substitute.For<ICompressionService>(), Substitute.For<IImportCkModelCommand>(),
            fixture.Provider.GetRequiredService<IImportRtModelCommand>());
    }

    private static async Task<RtEntity> ReadRawAsync(ExportEngineFixture fixture, OctoObjectId rtId)
    {
        var repository = await RepositoryAsync(fixture);
        using var session = await repository.GetSessionAsync();
        return (await repository.GetRawRtEntitiesByRtIdAsync(session, Continent, [rtId])).Single();
    }

    [Test]
    [Arguments(RtPrincipalKind.Client, new string[0])]
    [Arguments(RtPrincipalKind.Interactive, new[] { "TenantManagement" })]
    public async Task ImportRt_NamingTheSiblingWithTheRtIdOfAStoredEntity_FailsTheJob_AndChangesNothing(
        RtPrincipalKind principalKind, string[] roles)
    {
        var fixture = await ExportEngineFixture.GetAsync();
        await fixture.ResetAsync();
        var continentRtId = await StoreContinentAsync(fixture);

        var job = Job(fixture, File(continentRtId, Country.FullName, "rewritten"));
        Exception? exception = null;
        try
        {
            await job.ImportRtAsync(fixture.TenantId, ImportStrategy.Upsert, Key, "caller-10499", principalKind,
                roles, null);
        }
        catch (Exception e)
        {
            exception = e;
        }

        // The refusal of the engine's stored-type step: the not-found answer for the named type and the rtId, not an
        // earlier preflight that happens to name the rtId.
        RuntimeRepositoryException? notFound = null;
        for (var current = exception; current != null && notFound == null; current = current.InnerException)
        {
            notFound = current as RuntimeRepositoryException;
        }

        await Assert.That(notFound).IsNotNull();
        await Assert.That(notFound!.Message).Contains(continentRtId.ToString());
        await Assert.That(notFound.Message).Contains("not existing");
        await Assert.That(notFound.Message).Contains("for type 'ExportTest/Country'");
        var stored = await ReadRawAsync(fixture, continentRtId);
        await Assert.That(stored.CkTypeId!.FullName).IsEqualTo(Continent.FullName);
        await Assert.That(stored.GetAttributeValueOrDefault("Name")).IsEqualTo("Europe-10499");
    }

    [Test]
    [Arguments(RtPrincipalKind.Client, new string[0])]
    [Arguments(RtPrincipalKind.Interactive, new[] { "TenantManagement" })]
    public async Task ImportRt_TheSameFileWithANewRtId_IsImported(RtPrincipalKind principalKind, string[] roles)
    {
        var fixture = await ExportEngineFixture.GetAsync();
        await fixture.ResetAsync();
        await StoreContinentAsync(fixture);
        var newRtId = OctoObjectId.GenerateNewId();

        await Job(fixture, File(newRtId, Country.FullName, "Austria-10499")).ImportRtAsync(fixture.TenantId,
            ImportStrategy.Upsert, Key, "caller-10499", principalKind, roles, null);

        var repository = await RepositoryAsync(fixture);
        using var session = await repository.GetSessionAsync();
        var imported = (await repository.GetRtEntitiesByIdAsync(session, Country, [newRtId],
            RtEntityQueryOptions.Create())).Items.Single();
        await Assert.That(imported.GetAttributeValueOrDefault("Name")).IsEqualTo("Austria-10499");
    }
}
