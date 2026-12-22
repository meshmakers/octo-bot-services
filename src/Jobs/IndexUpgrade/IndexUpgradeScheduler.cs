using Hangfire;
using Hangfire.Server;
using System.Diagnostics;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.Jobs.IndexUpgrade;

/// <summary>How a start by an administrator ended (<see cref="IIndexUpgradeScheduler.Start" />).</summary>
public enum IndexUpgradeStartOutcome
{
    /// <summary>The tenant has a pending or running job, new or already there.</summary>
    Started,

    /// <summary><c>MaxConcurrent</c> is 0: nobody can start.</summary>
    SwitchedOff,

    /// <summary>The window is enabled but not open, and the caller is no system administrator.</summary>
    WindowClosed,

    /// <summary>The window is not enabled, and the caller is no system administrator.</summary>
    WindowSwitchedOff
}

/// <summary>Result of <see cref="IIndexUpgradeScheduler.Start" />.</summary>
/// <param name="Outcome">Whether the tenant has a job now, or why not</param>
/// <param name="JobId">The job, null when refused</param>
/// <param name="Created">True when this start created the job</param>
public sealed record IndexUpgradeStart(IndexUpgradeStartOutcome Outcome, string? JobId = null, bool Created = false);

/// <summary>Enqueues the index upgrade jobs (AB#9118).</summary>
public interface IIndexUpgradeScheduler
{
    /// <summary>
    ///     Enqueues the job of <paramref name="tenantId" /> (after <paramref name="delay" />, if given) unless it already
    ///     has one that is enqueued, scheduled or running (on any replica). Returns the job id and whether it is new.
    /// </summary>
    (string JobId, bool Created) Enqueue(string tenantId, string trigger, TimeSpan? delay = null);

    /// <summary>
    ///     A tenant was created or attached (<c>PosCreateTenant</c>, received by every replica; a restore and a copy
    ///     attach as well): enqueues its job when the schedule builds now (Immediate, or Window while a window is
    ///     open), after <see cref="IndexUpgradeOptions.StartDelay" />: the services set the tenant up first, and their
    ///     embedded CK imports need the index_update_lock of the tenant. Otherwise the next window picks the tenant up.
    ///     Never throws.
    /// </summary>
    void OnTenantCreatedOrAttached(string tenantId);

    /// <summary>
    ///     An administrator starts the upgrade of one tenant. While the schedule builds now (Immediate, or an open window)
    ///     every administrator can; otherwise only a system administrator, whose job then builds without a window. A tenant
    ///     with a pending or running job keeps it. The global limit holds; with <c>MaxConcurrent</c> 0 every start is
    ///     refused.
    /// </summary>
    /// <param name="tenantId">The tenant</param>
    /// <param name="callerIsSystemAdministrator">
    ///     Whether the caller is a system administrator, decided by the caller of this method from a validated token
    /// </param>
    IndexUpgradeStart Start(string tenantId, bool callerIsSystemAdministrator);
}

/// <inheritdoc />
public class IndexUpgradeScheduler(
    IBackgroundJobClient backgroundJobClient,
    IIndexUpgradeCoordination coordination,
    IOptions<IndexUpgradeOptions> options,
    ILogger<IndexUpgradeScheduler> logger,
    TimeProvider? timeProvider = null) : IIndexUpgradeScheduler
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public (string JobId, bool Created) Enqueue(string tenantId, string trigger, TimeSpan? delay = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var result = coordination.EnqueueOnce(tenantId, () => CreateJob(tenantId, trigger, delay));
        LogEnqueued(tenantId, trigger, result);
        return result;
    }

    private string CreateJob(string tenantId, string trigger, TimeSpan? delay) =>
        delay > TimeSpan.Zero
            ? backgroundJobClient.Schedule<IIndexUpgradeJob>(
                job => job.UpgradeTenantAsync(tenantId, trigger, JobCancellationToken.Null, null), delay.Value)
            : backgroundJobClient.Enqueue<IIndexUpgradeJob>(job =>
                job.UpgradeTenantAsync(tenantId, trigger, JobCancellationToken.Null, null));

    private void LogEnqueued(string tenantId, string trigger, (string JobId, bool Created) result)
    {
        if (result.Created)
        {
            logger.LogInformation("Index upgrade of tenant '{TenantId}' enqueued as job {JobId} ({Trigger})", tenantId,
                result.JobId, trigger);
        }
        else
        {
            logger.LogDebug("Index upgrade of tenant '{TenantId}' already has job {JobId}; nothing enqueued ({Trigger})",
                tenantId, result.JobId, trigger);
        }
    }

    /// <inheritdoc />
    public IndexUpgradeStart Start(string tenantId, bool callerIsSystemAdministrator)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var settings = options.Value;
        if (settings.MaxConcurrent <= 0)
        {
            return new IndexUpgradeStart(IndexUpgradeStartOutcome.SwitchedOff);
        }

        if (!callerIsSystemAdministrator && settings.Schedule != IndexUpgradeSchedule.Immediate)
        {
            if (!settings.Window.Enabled)
            {
                return new IndexUpgradeStart(IndexUpgradeStartOutcome.WindowSwitchedOff);
            }

            if (!IsWindowOpen())
            {
                return new IndexUpgradeStart(IndexUpgradeStartOutcome.WindowClosed);
            }
        }

        const string trigger = IndexUpgradeConstants.TriggerManual;
        var result = callerIsSystemAdministrator
            ? coordination.EnqueueOnceWithStartRequest(tenantId, () => CreateJob(tenantId, trigger, null))
            : coordination.EnqueueOnce(tenantId, () => CreateJob(tenantId, trigger, null));
        LogEnqueued(tenantId, trigger, result);
        return new IndexUpgradeStart(IndexUpgradeStartOutcome.Started, result.JobId, result.Created);
    }

    private bool IsWindowOpen() =>
        coordination.GetWindowClosesAt() is { } closesAt && closesAt > _time.GetUtcNow().UtcDateTime;

    /// <inheritdoc />
    public void OnTenantCreatedOrAttached(string tenantId)
    {
        try
        {
            var settings = options.Value;
            if (!settings.CanBuild)
            {
                logger.LogInformation(
                    "Tenant '{TenantId}' created or attached: the index upgrade is switched off", tenantId);
                return;
            }

            if (settings.Schedule != IndexUpgradeSchedule.Immediate && !IsWindowOpen())
            {
                logger.LogInformation(
                    "Tenant '{TenantId}' created or attached: its index upgrade waits for the next build window",
                    tenantId);
                return;
            }

            Enqueue(tenantId, IndexUpgradeConstants.TriggerTenantCreated, settings.StartDelay);
        }
        catch (Exception e)
        {
            // The tenant lifecycle must never fail because of the upgrade; the next sweep picks the tenant up.
            logger.LogWarning(e, "Could not enqueue the index upgrade of tenant '{TenantId}'", tenantId);
        }
    }
}

/// <summary>
///     Looks at every tenant and enqueues the index upgrade of each one that still has a legacy index of a collection
///     root of an Available model (AB#9118, AB#9322): once
///     after the service start (Immediate) and when the build window opens (Window). Every replica may run it; the
///     per-tenant dedupe makes that harmless. Tenants already in the new shape cost one <c>listIndexes</c> per
///     collection, no job and no index build.
/// </summary>
public interface IIndexUpgradeSweepJob
{
    /// <summary>
    ///     Runs the sweep. A tenant whose index list could not be read fails the run after every other tenant was
    ///     checked, so Hangfire retries it (tenants already enqueued are not enqueued twice).
    /// </summary>
    /// <param name="trigger"><see cref="IndexUpgradeConstants.TriggerAfterDeploy" /> or <see cref="IndexUpgradeConstants.TriggerWindow" /></param>
    /// <param name="cancellationToken">Hangfire's shutdown token</param>
    /// <param name="context">
    ///     Hangfire's perform context (enqueue <c>null</c>): the window opens at the creation time of this job, the
    ///     occurrence of the recurring job, so a retry of the sweep never opens a later window.
    /// </param>
    [JobDisplayName("Looking for tenants whose paging indexes need the upgrade ({0})")]
    [AutomaticRetry(Attempts = 3, DelaysInSeconds = [60, 300, 900], OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    Task RunAsync(string trigger, IJobCancellationToken? cancellationToken, PerformContext? context);
}

/// <inheritdoc />
public class IndexUpgradeSweepJob(
    ISystemContext systemContext,
    ITenantIndexInspector inspector,
    ICkCollectionRootReader collectionRoots,
    IIndexUpgradeScheduler scheduler,
    IIndexUpgradeCoordination coordination,
    IOptions<IndexUpgradeOptions> options,
    ILogger<IndexUpgradeSweepJob> logger,
    TimeProvider? timeProvider = null) : IIndexUpgradeSweepJob
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task RunAsync(string trigger, IJobCancellationToken? cancellationToken, PerformContext? context)
    {
        var settings = options.Value;
        var token = cancellationToken?.ShutdownToken ?? CancellationToken.None;
        if (!settings.CanBuild)
        {
            logger.LogInformation(
                "Index upgrade sweep ({Trigger}) skipped: the upgrade builds nothing (Schedule {Schedule}, " +
                "Window:Enabled {WindowEnabled}, MaxConcurrent {MaxConcurrent})",
                trigger, settings.Schedule, settings.Window.Enabled, settings.MaxConcurrent);
            return;
        }

        if (settings.Schedule != IndexUpgradeSchedule.Immediate && trigger == IndexUpgradeConstants.TriggerWindow)
        {
            // The window belongs to the occurrence of the recurring job (the creation time of this job), not to the time
            // of this attempt: a retry inside the window keeps its end, a retry after it opens nothing.
            var now = _time.GetUtcNow().UtcDateTime;
            var opensAt = context?.BackgroundJob?.CreatedAt ?? now;
            var closesAt = opensAt + settings.Window.MaxDuration;
            if (closesAt <= now)
            {
                logger.LogInformation(
                    "Index upgrade sweep ({Trigger}) skipped: its window ({OpensAt:O} - {ClosesAt:O}) is over",
                    trigger, opensAt, closesAt);
                return;
            }

            if (coordination.GetWindowClosesAt() is { } open && open >= closesAt)
            {
                logger.LogInformation("Index upgrade build window is open until {ClosesAt:O}", open);
            }
            else
            {
                coordination.OpenWindow(closesAt);
                logger.LogInformation("Index upgrade build window opened until {ClosesAt:O}", closesAt);
            }
        }

        if (!await systemContext.IsSystemTenantExistingAsync())
        {
            logger.LogInformation("Index upgrade sweep ({Trigger}) skipped: no system tenant yet", trigger);
            return;
        }

        // AB#9709: the run events reach Dash0 at the shipped level (Warn); see IndexUpgradeRunEvents.
        logger.LogWarning(IndexUpgradeRunEvents.RunStarted,
            IndexUpgradeRunEvents.RunStartedPrefix + " sweep ({Trigger}) looks at every tenant", trigger);
        var clock = Stopwatch.StartNew();
        var tenantCount = 0;
        int due = 0, enqueued = 0, failed = 0, leftoversOnly = 0, notAvailableIndexes = 0, orphanedIndexes = 0;
        try
        {
            var tenants = new List<(string TenantId, string DatabaseName)>
            {
                (systemContext.TenantId, systemContext.DatabaseName)
            };
            using (var adminSession = await systemContext.GetAdminSessionAsync())
            {
                var resultSet = await systemContext.GetAllTenantsAsync(adminSession);
                tenants.AddRange(resultSet.Items.Select(t => (t.TenantId, t.DatabaseName)));
            }

            tenantCount = tenants.Count;
            foreach (var (tenantId, databaseName) in tenants
                         .Where(t => !string.IsNullOrWhiteSpace(t.TenantId) && !string.IsNullOrWhiteSpace(t.DatabaseName))
                         .DistinctBy(t => t.TenantId, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var legacy = await inspector.FindLegacyIndexesAsync(databaseName, null, token);
                    if (legacy.Count == 0)
                    {
                        continue;
                    }

                    // AB#9322: only a tenant with a legacy index of an Available model's collection root gets a job;
                    // leftovers no job can change are counted but take no job and no index_update_lock. A model that
                    // becomes Available later turns its indexes managed, so a later sweep picks the tenant up.
                    var classification = await TryClassifyAsync(databaseName, legacy, token);
                    if (classification != null)
                    {
                        notAvailableIndexes += classification.NotAvailable.Count;
                        orphanedIndexes += classification.Orphaned.Count;
                        if (!classification.HasManaged)
                        {
                            leftoversOnly++;
                            logger.LogDebug(
                                "Index upgrade sweep ({Trigger}): tenant '{TenantId}' gets no job: {Warning}", trigger,
                                tenantId, classification.Warning());
                            continue;
                        }
                    }

                    due++;
                    if (scheduler.Enqueue(tenantId, trigger).Created)
                    {
                        enqueued++;
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    failed++;
                    logger.LogWarning(e, "Index upgrade sweep ({Trigger}): could not check tenant '{TenantId}'", trigger,
                        tenantId);
                }
            }
        }
        catch (Exception e)
        {
            // The service stopped (Hangfire runs the sweep again) or the tenant list could not be read.
            var result = e is OperationCanceledException ? IndexUpgradeRunResult.Incomplete : IndexUpgradeRunResult.Failed;
            logger.Log(IndexUpgradeRunEvents.EndLevel(result), IndexUpgradeRunEvents.RunEnded, e,
                IndexUpgradeRunEvents.RunEndedPrefix + " {Result}, sweep ({Trigger}) after {DurationMs} ms: " +
                "{TenantCount} tenant(s), {DueCount} with legacy indexes the engine upgrades, {EnqueuedCount} job(s) " +
                "enqueued before it stopped: {Reason}",
                result, trigger, (long)clock.Elapsed.TotalMilliseconds, tenantCount, due, enqueued, e.Message);
            throw;
        }

        var endResult = failed > 0 ? IndexUpgradeRunResult.Incomplete : IndexUpgradeRunResult.Completed;
        logger.Log(IndexUpgradeRunEvents.EndLevel(endResult), IndexUpgradeRunEvents.RunEnded,
            IndexUpgradeRunEvents.RunEndedPrefix + " {Result}, sweep ({Trigger}) done after {DurationMs} ms: " +
            "{TenantCount} tenant(s) checked, {DueCount} with legacy indexes the engine upgrades, {EnqueuedCount} job(s) " +
            "enqueued, {FailedCount} not checked; {LeftoversOnlyCount} tenant(s) with only leftovers no job can change, " +
            "no job for them; leftover legacy indexes across all checked tenants: model not Available " +
            "{ModelNotAvailableIndexCount}, orphaned {OrphanedIndexCount}",
            endResult, trigger, (long)clock.Elapsed.TotalMilliseconds, tenantCount, due, enqueued, failed,
            leftoversOnly, notAvailableIndexes, orphanedIndexes);
        if (failed > 0)
        {
            throw new InvalidOperationException(
                $"Index upgrade sweep ({trigger}): {failed} tenant(s) could not be checked; the sweep is retried.");
        }
    }

    /// <summary>
    ///     Classifies the legacy indexes of a tenant; null when its CK metadata cannot be read - the tenant is then
    ///     enqueued as before, and its job decides.
    /// </summary>
    private async Task<LegacyIndexClassification?> TryClassifyAsync(string databaseName,
        IReadOnlyList<LegacyIndex> legacy, CancellationToken cancellationToken)
    {
        try
        {
            return await LegacyIndexClassification.ClassifyAsync(collectionRoots, databaseName, legacy,
                cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e,
                "Index upgrade sweep: could not read the collection roots of database '{DatabaseName}'; the tenant is " +
                "enqueued and its job decides", databaseName);
            return null;
        }
    }
}
