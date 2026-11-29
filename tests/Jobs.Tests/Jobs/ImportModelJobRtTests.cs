using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Backend.Jobs.Commands;
using Meshmakers.Octo.Backend.Jobs.Jobs;
using Meshmakers.Octo.Common.DistributionEventHub.Payloads;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Jobs;

/// <summary>
///     AB#6392 — the ImportRt job runs the import on behalf of the initiating caller: the engine command is called
///     with a user-initiated caller context (blueprint-lock protection), never as a plain system import, also for
///     jobs enqueued without a caller and for a missing subject.
/// </summary>
public class ImportModelJobRtTests
{
    private readonly ILogger<ImportModelJob> _logger = Substitute.For<ILogger<ImportModelJob>>();
    private readonly ISystemContext _systemContext = Substitute.For<ISystemContext>();
    private readonly IDistributedCacheService _cacheService = Substitute.For<IDistributedCacheService>();
    private readonly IImportRtModelCommand _importRtModelCommand = Substitute.For<IImportRtModelCommand>();
    private readonly ITenantRepository _tenantRepository = Substitute.For<ITenantRepository>();

    private ImportModelJob CreateJob()
    {
        _importRtModelCommand.BlueprintLockSummary.Returns(RtImportBlueprintLockSummary.Empty);
        _systemContext.FindTenantRepositoryAsync("tenant-1").Returns(_tenantRepository);
        _cacheService.GetCacheStreamByIdAsync("tenant-1", "key-1").Returns(new CacheStream
        {
            Stream = new MemoryStream("{}"u8.ToArray()), ContentType = "application/json", FileName = "rt.json"
        });
        return new ImportModelJob(_logger, _systemContext, _cacheService, Substitute.For<ICompressionService>(),
            Substitute.For<IImportCkModelCommand>(), _importRtModelCommand);
    }

    [Test]
    public async Task ImportRtAsync_RunsOnBehalfOfTheInitiatingCaller()
    {
        await CreateJob().ImportRtAsync("tenant-1", ImportStrategy.Upsert, "key-1", "user-sub-1", null);

        await _importRtModelCommand.Received(1).ImportAsCallerAsync(_tenantRepository, Arg.Any<string>(),
            Arg.Any<string>(), ImportStrategy.Upsert,
            Arg.Is<RtImportCallerContext>(c => c.EnforceBlueprintLock && c.SubjectId == "user-sub-1"),
            Arg.Any<CancellationToken?>(), Arg.Any<RtImportBlankingPolicy>(),
            Arg.Any<IReadOnlyCollection<RtImportBlankingConfirmation>?>());
        await _importRtModelCommand.DidNotReceive().ImportAsync(Arg.Any<Meshmakers.Octo.Runtime.Contracts.Repositories.IRuntimeRepository>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ImportStrategy>(), Arg.Any<CancellationToken?>(),
            Arg.Any<RtImportBlankingPolicy>(), Arg.Any<IReadOnlyCollection<RtImportBlankingConfirmation>?>());
        await _cacheService.Received(1).DeleteCacheStreamAsync("tenant-1", "key-1");
    }

    [Test]
    public async Task ImportRtAsync_PassesTheCallersRolesToTheEngine()
    {
        // AB#10108: the engine applies the caller's data-permission write rules by these roles.
        await CreateJob().ImportRtAsync("tenant-1", ImportStrategy.Upsert, "key-1", "user-sub-1",
            RtPrincipalKind.Interactive, ["NoteOwner"], null);

        await _importRtModelCommand.Received(1).ImportAsCallerAsync(_tenantRepository, Arg.Any<string>(),
            Arg.Any<string>(), ImportStrategy.Upsert,
            Arg.Is<RtImportCallerContext>(c => c.SubjectId == "user-sub-1" &&
                                               c.PrincipalKind == RtPrincipalKind.Interactive && c.Roles != null &&
                                               c.Roles.Count == 1 && c.Roles.Contains("NoteOwner")),
            Arg.Any<CancellationToken?>(), Arg.Any<RtImportBlankingPolicy>(),
            Arg.Any<IReadOnlyCollection<RtImportBlankingConfirmation>?>());
    }

    [Test]
    public async Task ImportRtAsync_EmptyRoles_StayEmpty_NullRolesStayNull()
    {
        // Empty = a caller without roles; null = a job or message without roles (both fail closed in the engine,
        // but they are not the same and must not be mixed up on the way).
        await CreateJob().ImportRtAsync("tenant-1", ImportStrategy.Upsert, "key-1", "user-sub-1",
            RtPrincipalKind.Interactive, [], null);
        await CreateJob().ImportRtAsync("tenant-1", ImportStrategy.Insert, "key-1", "user-sub-1",
            RtPrincipalKind.Interactive, null);

        await _importRtModelCommand.Received(1).ImportAsCallerAsync(_tenantRepository, Arg.Any<string>(),
            Arg.Any<string>(), ImportStrategy.Upsert,
            Arg.Is<RtImportCallerContext>(c => c.Roles != null && c.Roles.Count == 0),
            Arg.Any<CancellationToken?>(), Arg.Any<RtImportBlankingPolicy>(),
            Arg.Any<IReadOnlyCollection<RtImportBlankingConfirmation>?>());
        await _importRtModelCommand.Received(1).ImportAsCallerAsync(_tenantRepository, Arg.Any<string>(),
            Arg.Any<string>(), ImportStrategy.Insert,
            Arg.Is<RtImportCallerContext>(c => c.Roles == null),
            Arg.Any<CancellationToken?>(), Arg.Any<RtImportBlankingPolicy>(),
            Arg.Any<IReadOnlyCollection<RtImportBlankingConfirmation>?>());
    }

    [Test]
    [Arguments(RtPrincipalKind.Interactive)]
    [Arguments(RtPrincipalKind.Client)]
    public async Task ImportRtAsync_PassesThePrincipalKindOfTheCallerToTheEngine(RtPrincipalKind kind)
    {
        // AB#8705: the kind the asset repository derived from the token reaches the engine's caller context
        await CreateJob().ImportRtAsync("tenant-1", ImportStrategy.Upsert, "key-1", "user-sub-1", kind, null);

        await _importRtModelCommand.Received(1).ImportAsCallerAsync(_tenantRepository, Arg.Any<string>(),
            Arg.Any<string>(), ImportStrategy.Upsert,
            Arg.Is<RtImportCallerContext>(c =>
                c.EnforceBlueprintLock && c.SubjectId == "user-sub-1" && c.PrincipalKind == kind),
            Arg.Any<CancellationToken?>(), Arg.Any<RtImportBlankingPolicy>(),
            Arg.Any<IReadOnlyCollection<RtImportBlankingConfirmation>?>());
    }

    [Test]
    public async Task ImportRtAsync_JobEnqueuedBeforeThePrincipalKind_RunsAsUnknown()
    {
        // AB#8705: the overload without the kind (jobs enqueued before) is Unknown, never Interactive
        await CreateJob().ImportRtAsync("tenant-1", ImportStrategy.Upsert, "key-1", "user-sub-1", null);

        await _importRtModelCommand.Received(1).ImportAsCallerAsync(_tenantRepository, Arg.Any<string>(),
            Arg.Any<string>(), ImportStrategy.Upsert,
            Arg.Is<RtImportCallerContext>(c => c.PrincipalKind == RtPrincipalKind.Unknown),
            Arg.Any<CancellationToken?>(), Arg.Any<RtImportBlankingPolicy>(),
            Arg.Any<IReadOnlyCollection<RtImportBlankingConfirmation>?>());
    }

    [Test]
    public async Task ImportRtAsync_JobWithoutCaller_IsStillProtected_NotSystem()
    {
        // overload kept for jobs enqueued before the caller was passed along
        await CreateJob().ImportRtAsync("tenant-1", ImportStrategy.Insert, "key-1", null);

        await _importRtModelCommand.Received(1).ImportAsCallerAsync(_tenantRepository, Arg.Any<string>(),
            Arg.Any<string>(), ImportStrategy.Insert,
            Arg.Is<RtImportCallerContext>(c => c.EnforceBlueprintLock && c.SubjectId == null),
            Arg.Any<CancellationToken?>(), Arg.Any<RtImportBlankingPolicy>(),
            Arg.Any<IReadOnlyCollection<RtImportBlankingConfirmation>?>());
    }

    [Test]
    public async Task ImportRtAsync_BlueprintLockedEntities_FailTheJob_AndKeepTheCacheFile()
    {
        _importRtModelCommand.ImportAsCallerAsync(Arg.Any<Meshmakers.Octo.Runtime.Contracts.Repositories.IRuntimeRepository>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ImportStrategy>(), Arg.Any<RtImportCallerContext>(),
                Arg.Any<CancellationToken?>(), Arg.Any<RtImportBlankingPolicy>(),
                Arg.Any<IReadOnlyCollection<RtImportBlankingConfirmation>?>())
            .Returns<Task>(_ => throw new ExchangeException("Import rejected [6384]: 2 entities are locked by blueprint", 6384));

        var job = CreateJob();

        await Assert.That(async () => await job.ImportRtAsync("tenant-1", ImportStrategy.Upsert, "key-1", "user-sub-1", null))
            .Throws<ExchangeException>();
        await _cacheService.DidNotReceive().DeleteCacheStreamAsync("tenant-1", "key-1");
    }

    [Test]
    public async Task ImportRtAsync_GenericCreateRefusal_FailsTheJobWithTheEngineMessage_AndKeepsTheCacheFile()
    {
        // The engine refuses a new entity of a type whose method replaces the generic create with ONE
        // ExchangeException (message 137). The job lets it pass unchanged, so the failed job carries the code, the
        // reason token and the CK type, method and rtId of the engine message as its exception message.
        const string engineMessage =
            "Import rejected [137] GENERIC_CREATE_REPLACED_BY_METHOD: 1 new entity cannot be created by an import " +
            "because a method replaces the generic create of its type. Nothing was written. Import refused: the new " +
            "entity '650000000000000000000001' of type 'Test/Account' cannot be created by an import because method " +
            "'Test/Account.Create-1' replaces the generic create (reason GENERIC_CREATE_REPLACED_BY_METHOD)";
        _importRtModelCommand.ImportAsCallerAsync(Arg.Any<Meshmakers.Octo.Runtime.Contracts.Repositories.IRuntimeRepository>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ImportStrategy>(), Arg.Any<RtImportCallerContext>(),
                Arg.Any<CancellationToken?>(), Arg.Any<RtImportBlankingPolicy>(),
                Arg.Any<IReadOnlyCollection<RtImportBlankingConfirmation>?>())
            .Returns<Task>(_ => throw new ExchangeException(engineMessage, 137));

        var job = CreateJob();

        var exception = await Assert
            .That(async () => await job.ImportRtAsync("tenant-1", ImportStrategy.Insert, "key-1", "user-sub-1", null))
            .Throws<ExchangeException>();
        await Assert.That(exception!.MessageNumber).IsEqualTo(137);
        await Assert.That(exception.Message).IsEqualTo(engineMessage);
        await _cacheService.DidNotReceive().DeleteCacheStreamAsync("tenant-1", "key-1");
    }
}
