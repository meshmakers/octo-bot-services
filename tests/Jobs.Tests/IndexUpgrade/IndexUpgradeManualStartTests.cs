using Hangfire;
using Hangfire.Common;
using Hangfire.Server;
using Hangfire.States;
using Hangfire.Storage;
using Meshmakers.Octo.Backend.Jobs.IndexUpgrade;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Meshmakers.Octo.Backend.Jobs.Tests.IndexUpgrade;

/// <summary>
///     The start of the index upgrade by an administrator: who can start when, and the permission of a system
///     administrator's start to build without a window. It belongs to one Hangfire job: every further try of the job keeps
///     it, a later job of the tenant does not have it.
/// </summary>
public class IndexUpgradeManualStartTests
{
    private const string TenantId = "tenant-a";
    private const string DatabaseName = "db-a";

    private readonly InMemoryIndexUpgradeCoordination _coordination = new();
    private readonly FakeTenantIndexes _indexes = new();
    private readonly RecordingRunStore _runs = new();
    private readonly IBackgroundJobClient _jobClient = Substitute.For<IBackgroundJobClient>();
    private readonly ISystemContext _systemContext = Substitute.For<ISystemContext>();
    private readonly ITenantContext _tenant = Substitute.For<ITenantContext>();
    private readonly List<Job> _created = [];
    private readonly EngineHook _engine = new();

    /// <summary>The production default: Window schedule, window off.</summary>
    private readonly IndexUpgradeOptions _options = new() { PollInterval = TimeSpan.FromMilliseconds(10) };

    public IndexUpgradeManualStartTests()
    {
        _jobClient.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns(call =>
        {
            _created.Add(call.Arg<Job>());
            return $"job-{_created.Count}";
        });
        _systemContext.TenantId.Returns("system");
        _systemContext.DatabaseName.Returns("db-system");
        _systemContext.GetAdminSessionAsync().Returns(_ => Substitute.For<IOctoAdminSession>());
        var registry = Substitute.For<IResultSet<OctoTenant>>();
        registry.Items.Returns([new OctoTenant("other", "db-other"), new OctoTenant(TenantId, DatabaseName)]);
        _systemContext.GetAllTenantsAsync(Arg.Any<IOctoAdminSession>(), Arg.Any<int?>(), Arg.Any<int?>())
            .Returns(registry);
        _systemContext.TryFindTenantContextAsync(TenantId).Returns(_tenant);
        _tenant.TenantId.Returns(TenantId);
        _tenant.DatabaseName.Returns(DatabaseName);
        _tenant.GetAdminSessionAsync().Returns(_ => Substitute.For<IOctoAdminSession>());
        _tenant.UpgradeTiebreakIndexesAsync(Arg.Any<IOctoAdminSession>(), Arg.Any<CancellationToken>())
            .Returns(call => EngineAsync(call.Arg<CancellationToken>()));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Start_SwitchedOff_IsRefusedForEverybody_AndCreatesNoJob(bool systemAdministrator)
    {
        _options.MaxConcurrent = 0;
        _options.Schedule = IndexUpgradeSchedule.Immediate;

        var start = Scheduler().Start(TenantId, systemAdministrator);

        await Assert.That(start.Outcome).IsEqualTo(IndexUpgradeStartOutcome.SwitchedOff);
        await Assert.That(_created).IsEmpty();
    }

    [Test]
    [Arguments(false, IndexUpgradeStartOutcome.WindowSwitchedOff)]
    [Arguments(true, IndexUpgradeStartOutcome.WindowClosed)]
    public async Task Start_OutsideTheWindow_NoSystemAdministrator_IsRefused_AndGivesAnExistingJobNoPermission(
        bool windowEnabled, IndexUpgradeStartOutcome expected)
    {
        _options.Window.Enabled = windowEnabled;
        _coordination.WindowClosesAt = DateTime.UtcNow.AddMinutes(-1);

        var withoutJob = Scheduler().Start(TenantId, false);
        await Assert.That(withoutJob.Outcome).IsEqualTo(expected);
        await Assert.That(_created).IsEmpty();

        var existing = Scheduler().Enqueue(TenantId, IndexUpgradeConstants.TriggerWindow).JobId;
        var withJob = Scheduler().Start(TenantId, false);
        await Assert.That(withJob.Outcome).IsEqualTo(expected);
        await Assert.That(withJob.JobId).IsNull();
        await Assert.That(_coordination.StartRequested).DoesNotContain(existing);
    }

    [Test]
    [Arguments(IndexUpgradeSchedule.Immediate)]
    [Arguments(IndexUpgradeSchedule.Window)]
    public async Task Start_WhileTheScheduleBuilds_EveryAdministratorCan_WithoutThePermission(
        IndexUpgradeSchedule schedule)
    {
        _options.Schedule = schedule;
        _options.Window.Enabled = true;
        _coordination.WindowClosesAt = DateTime.UtcNow.AddHours(1);

        var start = Scheduler().Start(TenantId, false);

        await Assert.That(start).IsEqualTo(new IndexUpgradeStart(IndexUpgradeStartOutcome.Started, "job-1", true));
        await Assert.That(_created.Single().Args[1]).IsEqualTo(IndexUpgradeConstants.TriggerManual);
        // The trigger alone grants nothing: this job stops when the window closes.
        await Assert.That(_coordination.StartRequested).IsEmpty();
    }

    [Test]
    public async Task Start_Twice_KeepsTheJob_AndSaysSo()
    {
        var first = Scheduler().Start(TenantId, true);
        var second = Scheduler().Start(TenantId, true);

        await Assert.That(first.Created).IsTrue();
        await Assert.That(second).IsEqualTo(new IndexUpgradeStart(IndexUpgradeStartOutcome.Started, first.JobId));
        await Assert.That(_created.Count).IsEqualTo(1);
    }

    [Test]
    public async Task WindowOff_SystemAdministratorStart_Builds_AlsoOnAJobWithAnotherTrigger()
    {
        AddLegacy("A");
        var existing = Scheduler().Enqueue(TenantId, IndexUpgradeConstants.TriggerTenantCreated).JobId;

        var start = Scheduler().Start(TenantId, true);
        await RunAsync(existing, IndexUpgradeConstants.TriggerTenantCreated);

        await Assert.That(start.JobId).IsEqualTo(existing);
        await Assert.That(start.Created).IsFalse();
        await Assert.That(_runs.Last[TenantId].Status).IsEqualTo(IndexUpgradeRunStatus.Succeeded);
        await Assert.That(_indexes.PendingCollections(DatabaseName)).IsEmpty();
    }

    [Test]
    public async Task WindowOff_ManualTriggerWithoutThePermission_BuildsNothing()
    {
        AddLegacy("A");

        await RunAsync("job-x");

        await Assert.That(_runs.Last[TenantId].Status).IsEqualTo(IndexUpgradeRunStatus.Deferred);
        await Assert.That(_indexes.PendingCollections(DatabaseName)).IsNotEmpty();
    }

    [Test]
    public async Task GlobalLimit_HoldsForASystemAdministratorStart_AndTheNextTryBuilds()
    {
        AddLegacy("A");
        var jobId = Scheduler().Start(TenantId, true).JobId!;
        using (_coordination.TryAcquireGlobalSlot(1))
        {
            await Assert.ThrowsAsync<IndexUpgradeDeferredException>(() => RunAsync(jobId));
        }

        await Assert.That(_indexes.PendingCollections(DatabaseName)).IsNotEmpty();
        await RunAsync(jobId);

        await Assert.That(_runs.Last[TenantId].Status).IsEqualTo(IndexUpgradeRunStatus.Succeeded);
    }

    [Test]
    public async Task Permission_SurvivesAYieldToACkImport_AndARetry_ThenEndsWithTheRun()
    {
        AddLegacy("A", "B", "C");
        var jobId = Scheduler().Start(TenantId, true).JobId!;

        // First try: a CK import asks to go first while collection A is rebuilt.
        _engine.BeforeCollection = async (collection, token) =>
        {
            if (collection.EndsWith('A'))
            {
                _coordination.RequestYield(TenantId, "import-1");
                await WaitForCancellationAsync(token);
            }
        };
        await Assert.ThrowsAsync<IndexUpgradeDeferredException>(() => RunAsync(jobId));
        await Assert.That(_runs.Last[TenantId].Error).Contains("Gave way to a CK import");
        _coordination.ClearYield(TenantId, "import-1");

        // Second try: a real failure, which Hangfire retries under the same job id.
        _engine.BeforeCollection = (collection, _) => collection.EndsWith('B')
            ? throw new InvalidOperationException("index build failed")
            : Task.CompletedTask;
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(jobId));

        // Third try: the rest is built although the window is still off.
        _engine.BeforeCollection = (_, _) => Task.CompletedTask;
        await RunAsync(jobId);
        await Assert.That(_runs.Last[TenantId].Status).IsEqualTo(IndexUpgradeRunStatus.Succeeded);
        await Assert.That(_indexes.PendingCollections(DatabaseName)).IsEmpty();

        // The run is over: the job itself has no permission left, and a later job of the tenant never had it.
        await Assert.That(_coordination.StartRequested).IsEmpty();
        _coordination.ActiveJobs.Remove(jobId);
        AddLegacy("D");
        var later = Scheduler().Enqueue(TenantId, IndexUpgradeConstants.TriggerWindow);
        await Assert.That(later.Created).IsTrue();
        await RunAsync(later.JobId, IndexUpgradeConstants.TriggerWindow);
        await Assert.That(_runs.Last[TenantId].Status).IsEqualTo(IndexUpgradeRunStatus.Deferred);
        await Assert.That(_indexes.PendingCollections(DatabaseName)).IsNotEmpty();
    }

    [Test]
    public async Task Permission_SurvivesAServiceStop()
    {
        AddLegacy("A", "B");
        var jobId = Scheduler().Start(TenantId, true).JobId!;
        using var shutdown = new CancellationTokenSource();
        _engine.BeforeCollection = async (_, token) =>
        {
            await shutdown.CancelAsync();
            await WaitForCancellationAsync(token);
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() => RunAsync(jobId, shutdown: shutdown.Token));
        await Assert.That(_runs.Last[TenantId].Status).IsEqualTo(IndexUpgradeRunStatus.Interrupted);

        _engine.BeforeCollection = (_, _) => Task.CompletedTask;
        await RunAsync(jobId);

        await Assert.That(_runs.Last[TenantId].Status).IsEqualTo(IndexUpgradeRunStatus.Succeeded);
    }

    [Test]
    public async Task WindowClosesDuringARun_ThatASystemAdministratorStartedMeanwhile_TheSameJobGoesOn()
    {
        AddLegacy("A", "B");
        _options.Window.Enabled = true;
        _coordination.WindowClosesAt = DateTime.UtcNow.AddMilliseconds(500);
        var jobId = Scheduler().Enqueue(TenantId, IndexUpgradeConstants.TriggerWindow).JobId;
        _engine.BeforeCollection = async (_, token) =>
        {
            Scheduler().Start(TenantId, true);
            await WaitForCancellationAsync(token);
        };

        await Assert.ThrowsAsync<IndexUpgradeDeferredException>(() =>
            RunAsync(jobId, IndexUpgradeConstants.TriggerWindow));
        _engine.BeforeCollection = (_, _) => Task.CompletedTask;
        await RunAsync(jobId, IndexUpgradeConstants.TriggerWindow);

        await Assert.That(_created.Count).IsEqualTo(1);
        await Assert.That(_runs.Last[TenantId].Status).IsEqualTo(IndexUpgradeRunStatus.Succeeded);
    }

    [Test]
    public async Task JobThatEndedAtTheClosedWindow_IsNotReusedByAStart()
    {
        // The job decided to end; until Hangfire marks it Succeeded it still counts as processing. A start in that moment
        // must not attach to it, or nothing would be built.
        AddLegacy("A");
        var ending = Scheduler().Enqueue(TenantId, IndexUpgradeConstants.TriggerTenantCreated).JobId;
        await RunAsync(ending);

        var start = Scheduler().Start(TenantId, true);

        await Assert.That(_coordination.ActiveJobs).Contains(ending);
        await Assert.That(start.Created).IsTrue();
        await Assert.That(start.JobId).IsNotEqualTo(ending);
    }

    [Test]
    public async Task CkImportWithoutTheLease_HoldsAStartedJobBack()
    {
        // Two imports run side by side while the window is off, the first ends, then an administrator starts the upgrade:
        // it must not begin before the second import ended.
        AddLegacy("A");
        var gate = new CkImportIndexUpgradeGate(_coordination, Options.Create(_options),
            NullLogger<CkImportIndexUpgradeGate>.Instance);
        var first = await gate.EnterAsync(TenantId, CancellationToken.None);
        var second = await gate.EnterAsync(TenantId, CancellationToken.None);
        first.Dispose();

        var jobId = Scheduler().Start(TenantId, true).JobId!;
        await Assert.ThrowsAsync<IndexUpgradeDeferredException>(() => RunAsync(jobId));
        await Assert.That(_indexes.PendingCollections(DatabaseName)).IsNotEmpty();

        second.Dispose();
        await RunAsync(jobId);
        await Assert.That(_runs.Last[TenantId].Status).IsEqualTo(IndexUpgradeRunStatus.Succeeded);
    }

    [Test]
    public async Task State_NamesCollectionsLeftoversLastRunAndJob()
    {
        AddLegacy("A", "B", "C", "D");
        _indexes.UpgradeOneCollection(DatabaseName, "RtEntity_A");
        _indexes.SetRoot(DatabaseName, "RtEntity_C", "Old-1.0.0", ModelState.ResolveFailed);
        _indexes.MarkOrphaned(DatabaseName, "RtEntity_D");
        await _runs.SaveAsync(new IndexUpgradeRunRecord { TenantId = TenantId, Status = IndexUpgradeRunStatus.Deferred });
        var jobId = Scheduler().Start(TenantId, true).JobId!;
        _coordination.RunningJobs.Add(jobId);

        var state = await StateReader().ReadAsync(TenantId);

        await Assert.That(state!.Classified).IsTrue();
        await Assert.That(state.Collections.ToList()).IsEquivalentTo(new List<IndexUpgradeCollectionState>
        {
            new("RtEntity_A", 0, 1, null, null),
            new("RtEntity_B", 1, 0, LegacyIndexCategory.Managed, null),
            new("RtEntity_C", 1, 0, LegacyIndexCategory.ModelNotAvailable, "Old-1.0.0"),
            new("RtEntity_D", 1, 0, LegacyIndexCategory.Orphaned, null)
        });
        await Assert.That(state.LastRun!.Status).IsEqualTo(IndexUpgradeRunStatus.Deferred);
        await Assert.That(state.ActiveJob).IsEqualTo(new IndexUpgradeActiveJob(jobId, true));
    }

    [Test]
    public async Task State_CkMetadataUnreadable_StillCountsTheIndexes()
    {
        AddLegacy("A");
        _indexes.FailRootReads = true;

        var state = await StateReader().ReadAsync(TenantId);

        await Assert.That(state!.Classified).IsFalse();
        await Assert.That(state.Collections.Single())
            .IsEqualTo(new IndexUpgradeCollectionState("RtEntity_A", 1, 0, null, null));
        await Assert.That(state.LastRun).IsNull();
        await Assert.That(state.ActiveJob).IsNull();
    }

    [Test]
    public async Task State_UnknownTenant_IsNull()
    {
        await Assert.That(await StateReader().ReadAsync("gone")).IsNull();
        await Assert.That(await StateReader().ExistsAsync("gone")).IsFalse();
        await Assert.That(await StateReader().ExistsAsync("SYSTEM")).IsTrue();
        await Assert.That(await StateReader().ExistsAsync("Tenant-A")).IsTrue();
    }

    [Test]
    [Arguments(TenantId)]
    [Arguments("system")]
    [Arguments("gone")]
    public async Task State_AndExists_NeverResolveTheTenant_BecauseThatWritesIntoIt(string tenantId)
    {
        await StateReader().ReadAsync(tenantId);
        await StateReader().ExistsAsync(tenantId);

        await _systemContext.DidNotReceiveWithAnyArgs().TryFindTenantContextAsync(default!);
        await _systemContext.DidNotReceiveWithAnyArgs().FindTenantContextAsync(default!);
    }

    private void AddLegacy(params string[] names)
    {
        foreach (var name in names)
        {
            _indexes.AddLegacy(DatabaseName, $"RtEntity_{name}", $"{name}_1", "attributes.name");
        }
    }

    private IndexUpgradeScheduler Scheduler() => new(_jobClient, _coordination, Options.Create(_options),
        NullLogger<IndexUpgradeScheduler>.Instance);

    private IndexUpgradeStateReader StateReader() => new(_systemContext, _indexes, _indexes, _coordination, _runs,
        NullLogger<IndexUpgradeStateReader>.Instance);

    /// <summary>One try of the Hangfire job <paramref name="jobId" />.</summary>
    private Task RunAsync(string jobId, string trigger = IndexUpgradeConstants.TriggerManual,
        CancellationToken shutdown = default)
    {
        var token = Substitute.For<IJobCancellationToken>();
        token.ShutdownToken.Returns(shutdown);
        var job = Job.FromExpression<IIndexUpgradeJob>(j => j.UpgradeTenantAsync(TenantId, trigger, null, null));
        var context = new PerformContext(Substitute.For<JobStorage>(), Substitute.For<IStorageConnection>(),
            new BackgroundJob(jobId, job, DateTime.UtcNow), token);
        return new IndexUpgradeJob(NullLogger<IndexUpgradeJob>.Instance, _systemContext, _indexes, _indexes,
            _coordination, _runs, Options.Create(_options)).UpgradeTenantAsync(TenantId, trigger, token, context);
    }

    private async Task EngineAsync(CancellationToken cancellationToken)
    {
        foreach (var collection in _indexes.PendingCollections(DatabaseName))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _engine.BeforeCollection(collection, cancellationToken);
            _indexes.UpgradeOneCollection(DatabaseName, collection);
        }
    }

    /// <summary>Like an index build: it ends normally, and the engine stops before the next collection.</summary>
    private static async Task WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(20), CancellationToken.None);
    }

    /// <summary>What happens while the engine rebuilds a collection.</summary>
    private sealed class EngineHook
    {
        public Func<string, CancellationToken, Task> BeforeCollection { get; set; } = (_, _) => Task.CompletedTask;
    }
}
