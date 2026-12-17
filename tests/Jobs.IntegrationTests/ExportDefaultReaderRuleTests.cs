using Meshmakers.Octo.Backend.Jobs.Commands;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ExportTestCkModel.Generated.ExportTest.v1;

namespace Meshmakers.Octo.Backend.Jobs.IntegrationTests;

/// <summary>
///     AB#11227 (S2 of the read gate AB#11219) — the default reader rule in Enforce under the two export commands,
///     against a real engine and MongoDB in a tenant without any data policy: the export runs with the requesting
///     caller's roles (<see cref="ExportCallerContext" />), so a role-less caller and a caller with an unrelated role
///     export no row, and a caller with the reader role exports every row.
/// </summary>
/// <remarks>The tests share the tenant of <see cref="ExportEngineFixture" />, so they run one after the other.</remarks>
[NotInParallel]
public class ExportDefaultReaderRuleTests
{
    private static readonly RtSecurityContext RoleLess = RtSecurityContext.ForUser("user-none", []);
    private static readonly RtSecurityContext Unrelated = RtSecurityContext.ForUser("user-other", ["TestOther"]);
    private static readonly RtSecurityContext Reader = RtSecurityContext.ForUser("user-reader", ["TenantReader"]);

    private static readonly RtDefaultReadPolicy Enforce = new(RtDefaultReadMode.Enforce,
        RtDefaultReadPolicy.DefaultRoles, RtDefaultReadPolicy.DefaultRolesByModel,
        RtDefaultReadPolicy.DefaultReplacementRolesByModel);

    private sealed record Seed(ExportEngineFixture Fixture, OctoObjectId Continent, OctoObjectId Query);

    private static async Task<Seed> SeedAsync()
    {
        var fixture = await ExportEngineFixture.GetAsync();
        await fixture.ResetAsync();
        var repository = await fixture.SystemContext.FindTenantRepositoryAsync(fixture.TenantId);

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var continent = await repository.CreateTransientRtEntityAsync<RtContinent>();
        continent.RtId = OctoObjectId.GenerateNewId();
        continent.Name = "Continent-Europe";
        await repository.InsertOneRtEntityAsync(session, continent);

        // A country needs its parent continent (ParentChild, minimum multiplicity One).
        var result = new OperationResult();
        foreach (var name in new[] { "Country-Austria", "Country-Germany" })
        {
            var country = await repository.CreateTransientRtEntityAsync<RtCountry>();
            country.RtId = OctoObjectId.GenerateNewId();
            country.Name = name;
            await repository.ApplyChangesAsync(session,
                new List<IEntityUpdateInfo<RtEntity>> { EntityUpdateInfo<RtEntity>.CreateInsert(country) },
                [
                    AssociationUpdateInfo.CreateInsert(
                        new RtEntityId(ExportTestCkIds.RtCkCountryTypeId, country.RtId),
                        new RtEntityId(ExportTestCkIds.RtCkContinentTypeId, continent.RtId),
                        SystemCkIds.RtCkParentChildRoleId)
                ], result);
        }

        await Assert.That(result.HasErrors).IsFalse();

        var query = await repository.CreateTransientRtEntityAsync<RtSimpleRtQuery>();
        query.RtId = OctoObjectId.GenerateNewId();
        query.Name = "Countries";
        query.QueryCkTypeId = ExportTestCkIds.RtCkCountryTypeId.SemanticVersionedFullName;
        query.Columns.Add("Name");
        await repository.InsertOneRtEntityAsync(session, query);
        await session.CommitTransactionAsync();

        fixture.Resolver.DefaultReadPolicy = Enforce;
        return new Seed(fixture, continent.RtId, query.RtId);
    }

    private static async Task<string> ExportByQueryAsync(Seed seed, RtSecurityContext caller)
    {
        var provider = seed.Fixture.Provider;
        var command = new ExportRtModelByQueryByQueryCommand(
            NullLogger<ExportRtModelByQueryByQueryCommand>.Instance, seed.Fixture.SystemContext,
            provider.GetRequiredService<ICkCacheService>(), provider.GetRequiredService<IRtEntityToTcDtoConverter>(),
            provider.GetRequiredService<IRtSerializer>());
        var file = Path.GetTempFileName();
        try
        {
            await command.ExportAsync(seed.Fixture.TenantId, seed.Query, caller, file, null);
            return await File.ReadAllTextAsync(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>
    ///     The export by query of a caller that may not read the stored query or its rows: either the export stops
    ///     because the query is not visible (empty text), or it runs and the read filter leaves out every row.
    /// </summary>
    private static async Task<string> ExportByQueryOrRefusedAsync(Seed seed, RtSecurityContext caller)
    {
        try
        {
            return await ExportByQueryAsync(seed, caller);
        }
        catch (CommandExecutionFailedException e) when (e.Message.Contains("does not exist"))
        {
            return string.Empty;
        }
    }

    private static async Task<string> ExportByDeepGraphAsync(Seed seed, RtSecurityContext caller)
    {
        var provider = seed.Fixture.Provider;
        var command = new ExportRtModelByDeepGraphCommand(
            NullLogger<ExportRtModelByDeepGraphCommand>.Instance, seed.Fixture.SystemContext,
            provider.GetRequiredService<ICkCacheService>(), provider.GetRequiredService<IRtEntityToTcDtoConverter>(),
            provider.GetRequiredService<IRtSerializer>());
        var request = new ExportRtByDeepGraphCommandRequest(seed.Fixture.TenantId, [seed.Continent],
            ExportTestCkIds.RtCkContinentTypeId);
        var file = Path.GetTempFileName();
        try
        {
            await command.ExportAsync(seed.Fixture.TenantId, request, caller, file, null);
            return await File.ReadAllTextAsync(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    public async Task RoleLessCaller_ExportsNoRow()
    {
        var seed = await SeedAsync();

        var byQuery = await ExportByQueryOrRefusedAsync(seed, RoleLess);
        var deepGraph = await ExportByDeepGraphAsync(seed, RoleLess);

        await Assert.That(byQuery).DoesNotContain("Country-");
        await Assert.That(deepGraph).DoesNotContain("Continent-Europe").And.DoesNotContain("Country-");
    }

    [Test]
    public async Task CallerWithAnUnrelatedRole_ExportsNoRow()
    {
        var seed = await SeedAsync();

        var byQuery = await ExportByQueryOrRefusedAsync(seed, Unrelated);
        var deepGraph = await ExportByDeepGraphAsync(seed, Unrelated);

        await Assert.That(byQuery).DoesNotContain("Country-");
        await Assert.That(deepGraph).DoesNotContain("Continent-Europe").And.DoesNotContain("Country-");
    }

    [Test]
    public async Task ReaderCaller_ExportsEveryRow()
    {
        var seed = await SeedAsync();

        var byQuery = await ExportByQueryAsync(seed, Reader);
        var deepGraph = await ExportByDeepGraphAsync(seed, Reader);

        await Assert.That(byQuery).Contains("Country-Austria").And.Contains("Country-Germany");
        await Assert.That(deepGraph).Contains("Continent-Europe").And.Contains("Country-Austria")
            .And.Contains("Country-Germany");
    }
}
