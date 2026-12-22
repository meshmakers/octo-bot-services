using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Meshmakers.Octo.Backend.Jobs.IndexUpgrade;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using NSubstitute;

namespace Meshmakers.Octo.Backend.Jobs.Tests.IndexUpgrade;

/// <summary>
///     AB#9118 — the shape rule by index keys, the deferral filter, the CK import gate and the start-up registration.
/// </summary>
public class IndexUpgradeBuildingBlocksTests
{
    [Test]
    [Arguments("{ ckTypeId: 1, 'attributes.name': 1, rtState: 1 }", true)]
    [Arguments("{ ckTypeId: 1, 'attributes.a': 1, 'attributes.b': 1, rtState: 1 }", true)]
    [Arguments("{ ckTypeId: 1, rtState: 1, 'attributes.a': 1 }", true)]
    [Arguments("{ ckTypeId: 1, 'attributes.name': 1, _id: 1, rtState: 1 }", false)]
    [Arguments("{ ckTypeId: 1, _id: 1, rtState: 1 }", false)]
    [Arguments("{ rtState: 1 }", false)]
    [Arguments("{ ckTypeId: 1, rtCreatedBy: 1 }", false)]
    [Arguments("{ 'attributes.name': 1, rtState: 1 }", false)]
    [Arguments("{ _fts: 'text', _ftsx: 1, ckTypeId: 1, rtState: 1 }", false)]
    public async Task Shape_IsDecidedByTheKeys(string keys, bool legacy)
    {
        var index = new BsonDocument { { "name", "Any_1" }, { "key", BsonDocument.Parse(keys) } };

        await Assert.That(LegacyIndexShape.IsLegacy(index)).IsEqualTo(legacy);
    }

    [Test]
    [Arguments("Type_1")]
    [Arguments("Type_1_id")]
    [Arguments("Type_1_id_a1b2c3")]
    [Arguments("attributes.name_1")]
    public async Task Shape_IgnoresTheName(string name)
    {
        var legacy = new BsonDocument
            { { "name", name }, { "key", BsonDocument.Parse("{ ckTypeId: 1, 'attributes.name': 1, rtState: 1 }") } };
        var upgraded = new BsonDocument
        {
            { "name", name }, { "key", BsonDocument.Parse("{ ckTypeId: 1, 'attributes.name': 1, _id: 1, rtState: 1 }") }
        };

        await Assert.That(LegacyIndexShape.IsLegacy(legacy)).IsTrue();
        await Assert.That(LegacyIndexShape.IsLegacy(upgraded)).IsFalse();
    }

    [Test]
    public async Task Shape_UniqueIndexesKeepTheirShape()
    {
        var unique = new BsonDocument
        {
            { "name", "Type_2" }, { "unique", true },
            { "key", BsonDocument.Parse("{ ckTypeId: 1, 'attributes.code': 1, rtState: 1 }") }
        };

        await Assert.That(LegacyIndexShape.IsLegacy(unique)).IsFalse();
    }

    [Test]
    [Arguments("ckTypeId,attributes.a,_id,rtState", true)]
    [Arguments("ckTypeId,attributes.a,attributes.b,_id,rtState", true)]
    [Arguments("ckTypeId,attributes.a,rtState", false)]
    [Arguments("ckTypeId,_id,rtState", false)]
    [Arguments("ckTypeId,_id,attributes.a,rtState", false)]
    [Arguments("ckTypeId,_fts,_ftsx,_id,rtState", false)]
    [Arguments("rtState", false)]
    [Arguments("_id", false)]
    public async Task UpgradedShape_IsDecidedByTheKeys(string keys, bool upgraded)
    {
        var index = new MongoDB.Bson.BsonDocument
        {
            { "name", "any" },
            { "key", new MongoDB.Bson.BsonDocument(keys.Split(',').Select(k => new MongoDB.Bson.BsonElement(k, 1))) }
        };

        await Assert.That(LegacyIndexShape.IsUpgraded(index)).IsEqualTo(upgraded);
        index["unique"] = true;
        await Assert.That(LegacyIndexShape.IsUpgraded(index)).IsFalse();
    }

    [Test]
    public async Task TiebreakKeys_PutIdRightBeforeRtState()
    {
        var keys = LegacyIndexShape.TiebreakKeysOf(["ckTypeId", "a", "b", "rtState"]);

        await Assert.That(keys.SequenceEqual(["ckTypeId", "a", "b", "_id", "rtState"])).IsTrue();
    }

    [Test]
    public async Task DeferFilter_TurnsADeferralIntoScheduled_AndLeavesOtherFailuresAlone()
    {
        var delay = TimeSpan.FromMinutes(2);
        var before = DateTime.UtcNow;
        var deferred = Elect(new FailedState(new IndexUpgradeDeferredException("busy", delay)));
        var after = DateTime.UtcNow;
        var failed = Elect(new FailedState(new InvalidOperationException("boom")));

        await Assert.That(deferred).IsTypeOf<ScheduledState>();
        var scheduled = (ScheduledState)deferred;
        await Assert.That(scheduled.Reason).IsEqualTo("busy");
        await Assert.That(scheduled.EnqueueAt).IsGreaterThanOrEqualTo(before + delay - TimeSpan.FromMilliseconds(1));
        await Assert.That(scheduled.EnqueueAt).IsLessThanOrEqualTo(after + delay + TimeSpan.FromMilliseconds(1));
        await Assert.That(failed).IsTypeOf<FailedState>();
    }

    [Test]
    public async Task DeferFilter_RunsBeforeAutomaticRetry()
    {
        // AutomaticRetry (order 20) would count the deferral as a failed attempt and finally fail the job.
        var method = typeof(IIndexUpgradeJob).GetMethod(nameof(IIndexUpgradeJob.UpgradeTenantAsync))!;
        var defer = method.GetCustomAttributes(typeof(IndexUpgradeDeferAttribute), false).Cast<JobFilterAttribute>()
            .Single();
        var retry = method.GetCustomAttributes(typeof(AutomaticRetryAttribute), false).Cast<JobFilterAttribute>()
            .Single();
        var queue = (QueueAttribute)method.GetCustomAttributes(typeof(QueueAttribute), false).Single();

        await Assert.That(defer.Order).IsLessThan(retry.Order);
        await Assert.That(queue.Queue).IsEqualTo(IndexUpgradeConstants.Queue);
    }

    [Test]
    public async Task ImportGate_FreeTenant_HoldsItUntilDisposed_AndClearsTheYieldRequest()
    {
        var coordination = new InMemoryIndexUpgradeCoordination();
        var gate = NewGate(coordination);

        var held = await gate.EnterAsync("t1", CancellationToken.None);

        await Assert.That(coordination.IsTenantHeld("t1")).IsTrue();
        held.Dispose();
        await Assert.That(coordination.IsTenantHeld("t1")).IsFalse();
        await Assert.That(coordination.IsYieldRequested("t1")).IsFalse();
    }

    [Test]
    public async Task ImportGate_WaitsForTheUpgrade_ThenHoldsTheTenant()
    {
        var coordination = new InMemoryIndexUpgradeCoordination();
        var upgrade = coordination.TryAcquireTenant("t1", TimeSpan.Zero)!;
        var gate = NewGate(coordination);

        var entering = gate.EnterAsync("t1", CancellationToken.None);
        await Task.Delay(200);
        await Assert.That(entering.IsCompleted).IsFalse();
        await Assert.That(coordination.IsYieldRequested("t1")).IsTrue();

        upgrade.Dispose();
        using var held = await entering.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(coordination.IsTenantHeld("t1")).IsTrue();
    }

    [Test]
    public async Task ImportGate_GivesUpAfterTheWaitTimeout_AndLetsTheImportRun()
    {
        var coordination = new InMemoryIndexUpgradeCoordination();
        using var upgrade = coordination.TryAcquireTenant("t1", TimeSpan.Zero);
        var gate = NewGate(coordination, TimeSpan.Zero);

        using var held = await gate.EnterAsync("t1", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(coordination.IsYieldRequested("t1")).IsFalse();
    }

    [Test]
    public async Task ImportGate_AttemptStartsAfterTheBudget_GivesUpWithoutWaiting()
    {
        // AB#9317: the thread pool starts the attempt only after the whole budget is used up.
        var clock = new ManualTimestampProvider();
        var coordination = Substitute.For<IIndexUpgradeCoordination>();
        var gate = NewGate(coordination, TimeSpan.FromSeconds(10), clock);
        var attempts = 0;
        gate.RunAttempt = (attempt, _) =>
        {
            attempts++;
            clock.Advance(TimeSpan.FromSeconds(11));
            return Task.FromResult(attempt());
        };

        using var held = await gate.EnterAsync("t1", CancellationToken.None);

        await Assert.That(attempts).IsEqualTo(1);
        coordination.DidNotReceiveWithAnyArgs().TryAcquireTenant(default!, default);
        coordination.Received(1).ClearYield("t1", Arg.Any<string>());
    }

    [Test]
    public async Task ImportGate_AttemptStartsLate_WaitsOnlyForTheRestOfTheBudget()
    {
        // AB#9317: every attempt starts 7 s late; it may wait only what is left of the 10 s budget, never longer.
        var clock = new ManualTimestampProvider();
        var timeout = TimeSpan.FromSeconds(10);
        var waits = new List<(TimeSpan Elapsed, TimeSpan Wait)>();
        var coordination = Substitute.For<IIndexUpgradeCoordination>();
        coordination.TryAcquireTenant("t1", Arg.Any<TimeSpan>()).Returns(call =>
        {
            var wait = call.ArgAt<TimeSpan>(1);
            waits.Add((clock.Elapsed, wait));
            clock.Advance(wait); // the storage waits the whole attempt and finds the tenant held
            return null;
        });
        var gate = NewGate(coordination, timeout, clock);
        gate.RunAttempt = (attempt, _) =>
        {
            clock.Advance(TimeSpan.FromSeconds(7));
            return Task.FromResult(attempt());
        };

        using var held = await gate.EnterAsync("t1", CancellationToken.None);

        await Assert.That(waits.Count).IsEqualTo(1);
        await Assert.That(waits[0].Wait).IsEqualTo(TimeSpan.FromSeconds(3));
        await Assert.That(waits.All(w => w.Elapsed + w.Wait <= timeout)).IsTrue();
        coordination.Received(1).ClearYield("t1", Arg.Any<string>());
    }

    [Test]
    public async Task ImportGate_CoordinationFailure_LetsTheImportRun()
    {
        var coordination = Substitute.For<IIndexUpgradeCoordination>();
        coordination.When(c => c.RequestYield(Arg.Any<string>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("down"));
        var gate = new CkImportIndexUpgradeGate(coordination,
            Options.Create(new IndexUpgradeOptions { Schedule = IndexUpgradeSchedule.Immediate }),
            NullLogger<CkImportIndexUpgradeGate>.Instance);

        using var held = await gate.EnterAsync("t1", CancellationToken.None);

        await Assert.That(held).IsNotNull();
        coordination.Received(1).RequestYield("t1", Arg.Any<string>());
        coordination.DidNotReceiveWithAnyArgs().TryAcquireTenant(default!, default);
    }

    [Test]
    public async Task Startup_InvalidCron_RemovesTheWindowJob_AndBuildsNothing()
    {
        var recurring = Substitute.For<IRecurringJobManager>();
        recurring.When(r => r.AddOrUpdate(Arg.Any<string>(), Arg.Any<Job>(), "not-a-cron",
                Arg.Any<RecurringJobOptions>()))
            .Do(_ => throw new ArgumentException("CRON expression is invalid", "cronExpression"));
        var client = Substitute.For<IBackgroundJobClient>();
        var options = new IndexUpgradeOptions
            { Schedule = IndexUpgradeSchedule.Window, Window = { Enabled = true, Cron = "not-a-cron" } };

        var done = IndexUpgradeStartup.Apply(Options.Create(options), recurring, client,
            new InMemoryIndexUpgradeCoordination(), NullLogger.Instance);

        await Assert.That(done).IsTrue();
        recurring.Received(1).AddOrUpdate(IndexUpgradeConstants.WindowRecurringJobId, Arg.Any<Job>(), "not-a-cron",
            Arg.Any<RecurringJobOptions>());
        recurring.Received(1).RemoveIfExists(IndexUpgradeConstants.WindowRecurringJobId);
        await Assert.That(client.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task Options_BlankCron_SwitchesTheWindowOff()
    {
        var options = new IndexUpgradeOptions
            { Schedule = IndexUpgradeSchedule.Window, Window = { Enabled = true, Cron = "  " } };

        options.Normalize();

        await Assert.That(options.Window.Enabled).IsFalse();
        await Assert.That(options.CanBuild).IsFalse();
    }

    [Test]
    public async Task ImportGate_UpgradeSwitchedOff_TouchesNoStorage()
    {
        // MaxConcurrent 0: nobody can start an upgrade, so a CK import neither waits nor writes.
        var coordination = Substitute.For<IIndexUpgradeCoordination>();
        var gate = new CkImportIndexUpgradeGate(coordination,
            Options.Create(new IndexUpgradeOptions { MaxConcurrent = 0 }), NullLogger<CkImportIndexUpgradeGate>.Instance);

        using var held = await gate.EnterAsync("t1", CancellationToken.None);

        await Assert.That(coordination.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task ImportGate_WindowOff_NoJob_ImportsRunAtOnceSideBySide()
    {
        // Production default (Window, window off): without a job nothing is waited for, not even another import, and
        // nobody takes the tenant lease (each attempt on a held lease would cost a wait).
        var coordination = new InMemoryIndexUpgradeCoordination();
        var gate = WindowOffGate(coordination);

        var first = gate.EnterAsync("t1", CancellationToken.None);
        var second = gate.EnterAsync("t1", CancellationToken.None);

        await Assert.That(first.IsCompletedSuccessfully).IsTrue();
        await Assert.That(second.IsCompletedSuccessfully).IsTrue();
        await Assert.That(coordination.IsTenantHeld("t1")).IsFalse();
        (await first).Dispose();
        // The second import still runs after the first one ended: a job started now must not begin.
        await Assert.That(coordination.IsYieldRequested("t1")).IsTrue();
        (await second).Dispose();
        await Assert.That(coordination.IsYieldRequested("t1")).IsFalse();
    }

    [Test]
    public async Task ImportGate_WindowOff_NoJob_RenewsItsRequestUntilTheImportEnds()
    {
        var clock = new FixedTimeProvider(DateTimeOffset.UtcNow);
        var coordination = new InMemoryIndexUpgradeCoordination(clock);
        var gate = WindowOffGate(coordination);
        gate.RenewInterval = TimeSpan.FromMilliseconds(20);

        using (await gate.EnterAsync("t1", CancellationToken.None))
        {
            clock.Now += IIndexUpgradeCoordination.YieldRequestLifetime * 3;
            var until = DateTime.UtcNow.AddSeconds(20);
            while (!coordination.IsYieldRequested("t1") && DateTime.UtcNow < until)
            {
                await Task.Delay(10);
            }

            await Assert.That(coordination.IsYieldRequested("t1")).IsTrue();
        }

        await Task.Delay(100);
        await Assert.That(coordination.IsYieldRequested("t1")).IsFalse();
    }

    [Test]
    public async Task ImportGate_WindowOff_WithAJob_WaitsForItAsInAWindow()
    {
        var coordination = new InMemoryIndexUpgradeCoordination();
        coordination.EnqueueOnceWithStartRequest("t1", () => "job-1");
        var upgrade = coordination.TryAcquireTenant("t1", TimeSpan.Zero)!;

        var entering = WindowOffGate(coordination).EnterAsync("t1", CancellationToken.None);
        await Task.Delay(200);
        await Assert.That(entering.IsCompleted).IsFalse();
        await Assert.That(coordination.IsYieldRequested("t1")).IsTrue();

        upgrade.Dispose();
        using var held = await entering.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(coordination.IsTenantHeld("t1")).IsTrue();
    }

    [Test]
    public async Task ImportGate_WindowOff_JobStartsWhileTheImportAnnouncesItself_WaitsForIt()
    {
        // The job became active between the first look and the request; it may have checked for requests before.
        var coordination = Substitute.For<IIndexUpgradeCoordination>();
        coordination.GetActiveJob("t1").Returns(null, new IndexUpgradeActiveJob("job-1", true));
        var lease = Substitute.For<IDisposable>();
        coordination.TryAcquireTenant("t1", Arg.Any<TimeSpan>()).Returns(null, lease);

        using var held = await WindowOffGate(coordination).EnterAsync("t1", CancellationToken.None);

        coordination.Received(2).TryAcquireTenant("t1", Arg.Any<TimeSpan>());
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ImportGate_WindowOff_RequestCannotBeWritten_TheImportRunsWithAWarning(bool readFailsToo)
    {
        var coordination = Substitute.For<IIndexUpgradeCoordination>();
        if (readFailsToo)
        {
            coordination.GetActiveJob("t1").Returns(_ => throw new InvalidOperationException("down"));
        }

        coordination.When(c => c.RequestYield(Arg.Any<string>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("down"));
        coordination.When(c => c.ClearYield(Arg.Any<string>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("down"));
        var logger = new ListLogger<CkImportIndexUpgradeGate>();

        var held = await WindowOffGate(coordination, logger).EnterAsync("t1", CancellationToken.None);

        await Assert.That(() => held.Dispose()).ThrowsNothing();
        await Assert.That(logger.Entries.Count(e => e.Item1 == LogLevel.Warning)).IsEqualTo(1);
        await Assert.That(logger.Entries.Any(e => e.Item1 > LogLevel.Warning)).IsFalse();
    }

    [Test]
    public async Task ImportGate_WindowOff_RequestCannotBeRenewed_TheImportRunsOn_WithOneWarning()
    {
        var requests = 0;
        var coordination = Substitute.For<IIndexUpgradeCoordination>();
        coordination.When(c => c.RequestYield(Arg.Any<string>(), Arg.Any<string>())).Do(_ =>
        {
            if (Interlocked.Increment(ref requests) > 1)
            {
                throw new InvalidOperationException("down");
            }
        });
        var logger = new ListLogger<CkImportIndexUpgradeGate>();
        var gate = WindowOffGate(coordination, logger);
        gate.RenewInterval = TimeSpan.FromMilliseconds(20);

        var held = await gate.EnterAsync("t1", CancellationToken.None);
        var until = DateTime.UtcNow.AddSeconds(20);
        while (Volatile.Read(ref requests) < 4 && DateTime.UtcNow < until)
        {
            await Task.Delay(10);
        }

        // Three renewals failed: each was tried again, none threw, and only the first is a warning.
        await Assert.That(Volatile.Read(ref requests)).IsGreaterThanOrEqualTo(4);
        await Assert.That(() => held.Dispose()).ThrowsNothing();
        await Assert.That(logger.Entries.Count(e => e.Item1 == LogLevel.Warning)).IsEqualTo(1);
        await Assert.That(logger.Entries.Any(e => e.Item1 > LogLevel.Warning)).IsFalse();
        coordination.Received(1).ClearYield("t1", Arg.Any<string>());
    }

    private static CkImportIndexUpgradeGate WindowOffGate(IIndexUpgradeCoordination coordination,
        ILogger<CkImportIndexUpgradeGate>? logger = null) =>
        new(coordination, Options.Create(new IndexUpgradeOptions()),
            logger ?? NullLogger<CkImportIndexUpgradeGate>.Instance);

    [Test]
    public async Task ImportGate_ConfigurationThatCannotBeRead_LetsTheImportRun()
    {
        var options = Substitute.For<IOptions<IndexUpgradeOptions>>();
        options.Value.Returns(_ => throw new InvalidOperationException("Failed to convert 'one' to Int32"));
        var gate = new CkImportIndexUpgradeGate(Substitute.For<IIndexUpgradeCoordination>(), options,
            NullLogger<CkImportIndexUpgradeGate>.Instance);

        using var held = await gate.EnterAsync("t1", CancellationToken.None);

        await Assert.That(held).IsNotNull();
    }

    [Test]
    public async Task ImportGate_TwoImportsWait_TheFirstGivingUpLeavesTheSecondRequest()
    {
        var coordination = new InMemoryIndexUpgradeCoordination();
        using var upgrade = coordination.TryAcquireTenant("t1", TimeSpan.Zero);
        var giveUpSoon = NewGate(coordination, TimeSpan.FromMilliseconds(300));
        var waitLong = NewGate(coordination, TimeSpan.FromMinutes(5));
        using var cancel = new CancellationTokenSource();

        var second = waitLong.EnterAsync("t1", cancel.Token);
        using (await giveUpSoon.EnterAsync("t1", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)))
        {
        }

        await Assert.That(coordination.IsYieldRequested("t1")).IsTrue();
        await cancel.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => second);
        await Assert.That(coordination.IsYieldRequested("t1")).IsFalse();
    }

    [Test]
    public async Task Startup_TwoReplicasStartingTogether_ScheduleOneSweep()
    {
        var coordination = new InMemoryIndexUpgradeCoordination();
        var client = Substitute.For<IBackgroundJobClient>();
        client.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns("sweep-1");
        var options = new IndexUpgradeOptions { Schedule = IndexUpgradeSchedule.Immediate };

        IndexUpgradeStartup.Apply(Options.Create(options), Substitute.For<IRecurringJobManager>(), client, coordination,
            NullLogger.Instance);
        IndexUpgradeStartup.Apply(Options.Create(options), Substitute.For<IRecurringJobManager>(), client, coordination,
            NullLogger.Instance);

        client.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        await Task.CompletedTask;
    }

    [Test]
    public async Task Startup_Immediate_SchedulesOneSweepAfterTheStartDelay_AndRemovesTheWindowJob()
    {
        var recurring = Substitute.For<IRecurringJobManager>();
        var client = Substitute.For<IBackgroundJobClient>();
        client.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns("sweep-1");
        var options = new IndexUpgradeOptions
            { Schedule = IndexUpgradeSchedule.Immediate, StartDelay = TimeSpan.FromMinutes(5) };

        var before = DateTime.UtcNow;
        IndexUpgradeStartup.Apply(Options.Create(options), recurring, client, new InMemoryIndexUpgradeCoordination(),
            NullLogger.Instance);
        var after = DateTime.UtcNow;

        recurring.Received(1).RemoveIfExists(IndexUpgradeConstants.WindowRecurringJobId);
        client.Received(1).Create(
            Arg.Is<Job>(j => j.Type == typeof(IIndexUpgradeSweepJob) &&
                             (string)j.Args[0] == IndexUpgradeConstants.TriggerAfterDeploy),
            Arg.Is<IState>(s => s is ScheduledState));
        var scheduled = (ScheduledState)client.ReceivedCalls().Single().GetArguments()[1]!;
        await Assert.That(scheduled.EnqueueAt).IsGreaterThanOrEqualTo(before + options.StartDelay - TimeSpan.FromMilliseconds(1));
        await Assert.That(scheduled.EnqueueAt).IsLessThanOrEqualTo(after + options.StartDelay + TimeSpan.FromMilliseconds(1));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Startup_WindowEnabled_RegistersTheWindowJobAtItsCron_AndSchedulesNoSweep()
    {
        var recurring = Substitute.For<IRecurringJobManager>();
        var client = Substitute.For<IBackgroundJobClient>();
        var options = new IndexUpgradeOptions
            { Schedule = IndexUpgradeSchedule.Window, Window = { Enabled = true, Cron = "0 2 * * *" } };

        IndexUpgradeStartup.Apply(Options.Create(options), recurring, client, new InMemoryIndexUpgradeCoordination(),
            NullLogger.Instance);

        recurring.Received(1).AddOrUpdate(IndexUpgradeConstants.WindowRecurringJobId, Arg.Any<Job>(), "0 2 * * *",
            Arg.Any<RecurringJobOptions>());
        client.DidNotReceiveWithAnyArgs().Create(default!, default!);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Startup_DefaultOptions_BuildNothing()
    {
        // The code default is the production setting: Window with the window off.
        var recurring = Substitute.For<IRecurringJobManager>();
        var client = Substitute.For<IBackgroundJobClient>();

        IndexUpgradeStartup.Apply(Options.Create(new IndexUpgradeOptions()), recurring, client,
            new InMemoryIndexUpgradeCoordination(), NullLogger.Instance);

        recurring.Received(1).RemoveIfExists(IndexUpgradeConstants.WindowRecurringJobId);
        recurring.DidNotReceiveWithAnyArgs().AddOrUpdate(default!, default!, default!, default!);
        client.DidNotReceiveWithAnyArgs().Create(default!, default!);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Startup_StorageFailure_DoesNotStopTheService()
    {
        var recurring = Substitute.For<IRecurringJobManager>();
        recurring.When(r => r.RemoveIfExists(Arg.Any<string>())).Do(_ => throw new InvalidOperationException("down"));

        var options = new IndexUpgradeOptions { Schedule = IndexUpgradeSchedule.Immediate };

        var registered = IndexUpgradeStartup.Apply(Options.Create(options), recurring,
            Substitute.For<IBackgroundJobClient>(), new InMemoryIndexUpgradeCoordination(), NullLogger.Instance);

        await Assert.That(registered).IsFalse(); // the background service tries again
    }

    [Test]
    public async Task Startup_ConfigurationThatCannotBeRead_DoesNotStopTheService_AndRegistersNothing()
    {
        var options = Substitute.For<IOptions<IndexUpgradeOptions>>();
        options.Value.Returns(_ => throw new InvalidOperationException("Failed to convert 'Imediate'"));
        var recurring = Substitute.For<IRecurringJobManager>();
        var client = Substitute.For<IBackgroundJobClient>();

        var done = IndexUpgradeStartup.Apply(options, recurring, client, new InMemoryIndexUpgradeCoordination(),
            NullLogger.Instance);

        await Assert.That(done).IsTrue();
        await Assert.That(recurring.ReceivedCalls()).IsEmpty();
        await Assert.That(client.ReceivedCalls()).IsEmpty();
    }

    [Test]
    [Arguments(7)]
    [Arguments(-1)]
    public async Task Options_ValuesOutsideTheirRange_BecomeSafe(int schedule)
    {
        var options = new IndexUpgradeOptions
        {
            Schedule = (IndexUpgradeSchedule)schedule, Window = { Enabled = true }, MaxConcurrent = -2,
            PollInterval = TimeSpan.FromMilliseconds(-2), RetryDelay = TimeSpan.MaxValue
        };

        options.Normalize();

        await Assert.That(options.Schedule).IsEqualTo(IndexUpgradeSchedule.Window);
        await Assert.That(options.Window.Enabled).IsFalse();
        await Assert.That(options.MaxConcurrent).IsEqualTo(0);
        await Assert.That(options.PollInterval).IsEqualTo(TimeSpan.FromSeconds(5));
        await Assert.That(options.RetryDelay).IsEqualTo(TimeSpan.FromMinutes(5));
        await Assert.That(options.CanBuild).IsFalse();
    }

    private static CkImportIndexUpgradeGate NewGate(IIndexUpgradeCoordination coordination,
        TimeSpan? waitTimeout = null, TimeProvider? timeProvider = null) =>
        new(coordination,
            Options.Create(new IndexUpgradeOptions
            {
                Schedule = IndexUpgradeSchedule.Immediate, ImportWaitTimeout = waitTimeout ?? TimeSpan.FromMinutes(5)
            }), NullLogger<CkImportIndexUpgradeGate>.Instance, timeProvider);

    private static IState Elect(IState candidate)
    {
        var storage = Substitute.For<JobStorage>();
        var connection = Substitute.For<IStorageConnection>();
        var transaction = Substitute.For<IWriteOnlyTransaction>();
        var job = new BackgroundJob("1", Job.FromExpression<IIndexUpgradeJob>(j => j.UpgradeTenantAsync("t", "x", null, null)),
            DateTime.UtcNow);
        var apply = new ApplyStateContext(storage, connection, transaction, job, candidate, ProcessingState.StateName);
        var context = new ElectStateContext(apply);
        new IndexUpgradeDeferAttribute().OnStateElection(context);
        return context.CandidateState;
    }
}
