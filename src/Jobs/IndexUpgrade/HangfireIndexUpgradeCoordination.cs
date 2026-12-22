using System.Globalization;
using Hangfire;
using Hangfire.States;
using Hangfire.Storage;
using Meshmakers.Octo.Backend.Jobs.Services;

namespace Meshmakers.Octo.Backend.Jobs.IndexUpgrade;

/// <summary>
///     <see cref="IIndexUpgradeCoordination" /> on the Hangfire job storage (the bot's job database, shared by all
///     replicas): distributed locks for the global slots and the tenant lease (<see cref="HangfireDistributedLockOwner" />,
///     kept alive by the storage's heartbeat and expiring after a process was killed), hashes for the rest.
/// </summary>
/// <remarks>
///     The global limit is an own lease and not Hangfire's <c>DisableConcurrentExecution</c>: that attribute waits for
///     its lock up to a timeout and then fails the job (<c>DistributedLockTimeoutException</c>), so a rebuild of a large
///     tenant that runs for hours would turn every waiting tenant into a failed job, retry after retry. Here a job that
///     finds every slot held ends <c>Scheduled</c> again (<see cref="IndexUpgradeDeferredException" />) and never holds
///     a worker while it waits.
/// </remarks>
public class HangfireIndexUpgradeCoordination : IIndexUpgradeCoordination
{
    internal const string SlotResourcePrefix = "octo:index-upgrade:slot:";
    internal const string TenantResourcePrefix = "octo:index-upgrade:tenant:";
    internal const string EnqueueResourcePrefix = "octo:index-upgrade:enqueue:";
    internal const string JobHashPrefix = "octo:index-upgrade:job:";
    internal const string YieldHashPrefix = "octo:index-upgrade:yield:"; // a set: one item per waiting CK import
    internal const string WindowHash = "octo:index-upgrade:window";

    /// <summary>
    ///     Hangfire job parameter of a job a system administrator started: it may build outside the build window. A job
    ///     parameter lives with the job id, so it survives every reschedule and requeue of the job and never reaches
    ///     another job.
    /// </summary>
    internal const string StartRequestedParameter = "OctoIndexUpgradeStartRequested";
    internal static readonly TimeSpan EnqueueLockTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     How long taking a free slot may take. Not zero: the storage's lock must get at least one attempt; a held slot
    ///     costs the caller this time once per slot.
    /// </summary>
    internal static readonly TimeSpan SlotAttemptTimeout = TimeSpan.FromMilliseconds(500);

    private static readonly HashSet<string> ActiveStates =
    [
        EnqueuedState.StateName, ScheduledState.StateName, ProcessingState.StateName, AwaitingState.StateName
    ];

    private readonly Func<JobStorage> _storage;
    private readonly TimeProvider _time;

    /// <summary>Constructor using <see cref="JobStorage.Current" />.</summary>
    public HangfireIndexUpgradeCoordination() : this(() => JobStorage.Current)
    {
    }

    /// <summary>Constructor.</summary>
    /// <param name="storage">Resolves the job storage</param>
    /// <param name="timeProvider">Clock (tests)</param>
    public HangfireIndexUpgradeCoordination(Func<JobStorage> storage, TimeProvider? timeProvider = null)
    {
        _storage = storage;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public IDisposable? TryAcquireGlobalSlot(int maxConcurrent)
    {
        for (var slot = 0; slot < maxConcurrent; slot++)
        {
            var held = Acquire(SlotResourcePrefix + slot.ToString(CultureInfo.InvariantCulture), SlotAttemptTimeout);
            if (held != null)
            {
                return held;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public IDisposable? TryAcquireTenant(string tenantId, TimeSpan timeout) =>
        Acquire(TenantResourcePrefix + Key(tenantId), timeout < SlotAttemptTimeout ? SlotAttemptTimeout : timeout);

    /// <inheritdoc />
    public (string JobId, bool Created) EnqueueOnce(string tenantId, Func<string> enqueue) =>
        EnqueueOnce(tenantId, enqueue, false);

    /// <inheritdoc />
    public (string JobId, bool Created) EnqueueOnceWithStartRequest(string tenantId, Func<string> enqueue) =>
        EnqueueOnce(tenantId, enqueue, true);

    private (string JobId, bool Created) EnqueueOnce(string tenantId, Func<string> enqueue, bool startRequested)
    {
        var key = Key(tenantId);
        using var held = AcquireEnqueueLock(tenantId, key);
        using var connection = _storage().GetConnection();
        if (FindActiveJob(connection, key) is { } existing)
        {
            if (startRequested)
            {
                connection.SetJobParameter(existing.JobId, StartRequestedParameter, True);
            }

            return (existing.JobId, false);
        }

        var jobId = enqueue();
        if (startRequested)
        {
            // A worker may run the new job already. When it meets a closed window it asks TryEndAtClosedWindow, which
            // waits for the lock held here, so it sees the parameter.
            connection.SetJobParameter(jobId, StartRequestedParameter, True);
        }

        SetHash(connection, JobHashPrefix + key, "jobId", jobId);
        return (jobId, true);
    }

    /// <inheritdoc />
    public bool TryEndAtClosedWindow(string tenantId, string? jobId)
    {
        if (string.IsNullOrEmpty(jobId))
        {
            return true;
        }

        var key = Key(tenantId);
        using var held = AcquireEnqueueLock(tenantId, key);
        using var connection = _storage().GetConnection();
        if (IsStartRequested(connection, jobId))
        {
            return false;
        }

        if (GetHashValue(connection, JobHashPrefix + key, "jobId") == jobId)
        {
            SetHash(connection, JobHashPrefix + key, "jobId", "");
        }

        return true;
    }

    /// <inheritdoc />
    public void ClearStartRequest(string jobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        using var connection = _storage().GetConnection();
        if (IsStartRequested(connection, jobId))
        {
            connection.SetJobParameter(jobId, StartRequestedParameter, "false");
        }
    }

    /// <inheritdoc />
    public IndexUpgradeActiveJob? GetActiveJob(string tenantId)
    {
        using var connection = _storage().GetConnection();
        return FindActiveJob(connection, Key(tenantId));
    }

    private const string True = "true";

    private static bool IsStartRequested(IStorageConnection connection, string jobId) =>
        connection.GetJobParameter(jobId, StartRequestedParameter) == True;

    private static IndexUpgradeActiveJob? FindActiveJob(IStorageConnection connection, string key)
    {
        var jobId = GetHashValue(connection, JobHashPrefix + key, "jobId");
        return !string.IsNullOrEmpty(jobId) && connection.GetStateData(jobId)?.Name is { } state &&
               ActiveStates.Contains(state)
            ? new IndexUpgradeActiveJob(jobId, state == ProcessingState.StateName)
            : null;
    }

    private IDisposable AcquireEnqueueLock(string tenantId, string key) =>
        Acquire(EnqueueResourcePrefix + key, EnqueueLockTimeout) ??
        throw new TimeoutException($"Could not take the enqueue lock of the index upgrade of tenant '{tenantId}'.");

    /// <inheritdoc />
    public string? GetJobId(string tenantId)
    {
        using var connection = _storage().GetConnection();
        var jobId = GetHashValue(connection, JobHashPrefix + Key(tenantId), "jobId");
        return string.IsNullOrEmpty(jobId) ? null : jobId;
    }

    /// <inheritdoc />
    public void RequestYield(string tenantId, string requestId)
    {
        // One set item per import: "<requestId>|<time>". A renewal replaces only the item of this import.
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        var key = YieldHashPrefix + Key(tenantId);
        using var connection = _storage().GetConnection();
        var own = connection.GetAllItemsFromSet(key).Where(i => i.StartsWith(requestId + "|", StringComparison.Ordinal))
            .ToList();
        using var transaction = connection.CreateWriteTransaction();
        foreach (var item in own)
        {
            transaction.RemoveFromSet(key, item);
        }

        transaction.AddToSet(key,
            requestId + "|" + _time.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        transaction.Commit();
    }

    /// <inheritdoc />
    public bool IsYieldRequested(string tenantId)
    {
        using var connection = _storage().GetConnection();
        var now = _time.GetUtcNow().UtcDateTime;
        return connection.GetAllItemsFromSet(YieldHashPrefix + Key(tenantId))
            .Select(i => ParseTime(i[(i.IndexOf('|') + 1)..]))
            .Any(at => at != null && now - at.Value < IIndexUpgradeCoordination.YieldRequestLifetime);
    }

    /// <inheritdoc />
    public void ClearYield(string tenantId, string requestId)
    {
        // Removes only the items of this import; the requests of other imports stay. Stale items of crashed imports
        // no longer count after YieldRequestLifetime and are removed by the next import that clears.
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        var key = YieldHashPrefix + Key(tenantId);
        using var connection = _storage().GetConnection();
        var now = _time.GetUtcNow().UtcDateTime;
        var remove = connection.GetAllItemsFromSet(key).Where(i =>
                i.StartsWith(requestId + "|", StringComparison.Ordinal) ||
                !(ParseTime(i[(i.IndexOf('|') + 1)..]) is { } at &&
                  now - at < IIndexUpgradeCoordination.YieldRequestLifetime))
            .ToList();
        if (remove.Count == 0)
        {
            return;
        }

        using var transaction = connection.CreateWriteTransaction();
        foreach (var item in remove)
        {
            transaction.RemoveFromSet(key, item);
        }

        transaction.Commit();
    }

    /// <inheritdoc />
    public DateTime? GetWindowClosesAt()
    {
        using var connection = _storage().GetConnection();
        return ParseTime(GetHashValue(connection, WindowHash, "closesAt"));
    }

    /// <inheritdoc />
    public void OpenWindow(DateTime closesAtUtc)
    {
        using var connection = _storage().GetConnection();
        SetHash(connection, WindowHash, "closesAt",
            closesAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
    }

    private IDisposable? Acquire(string resource, TimeSpan timeout)
    {
        var owner = new HangfireDistributedLockOwner(_storage, resource, timeout, "octo-index-upgrade-lock");
        return owner.Start() ? new QuietRelease(owner) : null;
    }

    /// <summary>
    ///     Releases a lease and swallows a failed release: the lock then expires with its lifetime. A failed delete must
    ///     not replace the outcome of the CK import or upgrade that held it (a completed batch import would be retried
    ///     after its cache keys are gone, a deferral would turn into an ordinary failure).
    /// </summary>
    private sealed class QuietRelease(IDisposable inner) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                inner.Dispose();
            }
            catch (Exception)
            {
                // The lock expires (Hangfire.Mongo DistributedLockLifetime).
            }
        }
    }

    private static void SetHash(IStorageConnection connection, string key, string field, string value)
    {
        using var transaction = connection.CreateWriteTransaction();
        transaction.SetRangeInHash(key, [new KeyValuePair<string, string>(field, value)]);
        transaction.Commit();
    }

    private static string? GetHashValue(IStorageConnection connection, string key, string field) =>
        connection.GetAllEntriesFromHash(key) is { } entries && entries.TryGetValue(field, out var value) ? value : null;

    private static DateTime? ParseTime(string? value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed.ToUniversalTime()
            : null;

    private static string Key(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return tenantId.Trim().ToLowerInvariant();
    }
}
