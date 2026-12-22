using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.Jobs.IndexUpgrade;

/// <summary>
///     Lets a CK import go before the index upgrade of its tenant. The engine holds the tenant's
///     <c>index_update_lock</c> while it rebuilds one collection and releases it between collections; the rebuild of a
///     large collection takes much longer than the 90 s a CK import waits for that lock before it fails. So a CK import
///     job of this service first asks a running upgrade to stop before its next collection and waits for the tenant lease;
///     the upgrade is scheduled again and continues after the import.
/// </summary>
/// <remarks>
///     The gate works whenever an upgrade can run at all (<see cref="IndexUpgradeOptions.MaxConcurrent" /> above 0), also
///     while the build window is closed or switched off: a system administrator can start a job then. While the
///     configuration builds nothing by itself and the tenant has no pending or running job, the import never waits for an
///     upgrade: it runs at once, several imports side by side, and keeps a yield request until it ends, so that a job
///     started meanwhile does not begin before.
/// </remarks>
public interface ICkImportIndexUpgradeGate
{
    /// <summary>
    ///     Waits until no index upgrade of <paramref name="tenantId" /> runs and holds it off until the returned handle
    ///     is disposed. Gives up after <see cref="IndexUpgradeOptions.ImportWaitTimeout" /> and returns a handle that
    ///     holds nothing; never throws except for cancellation.
    /// </summary>
    Task<IDisposable> EnterAsync(string tenantId, CancellationToken cancellationToken);
}

/// <inheritdoc />
public class CkImportIndexUpgradeGate(
    IIndexUpgradeCoordination coordination,
    IOptions<IndexUpgradeOptions> options,
    ILogger<CkImportIndexUpgradeGate> logger,
    TimeProvider? timeProvider = null) : ICkImportIndexUpgradeGate
{
    /// <summary>How long one attempt to take the tenant lease waits at most; the yield request is renewed after each.</summary>
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The shortest lock wait of the job storage (<see cref="HangfireIndexUpgradeCoordination" />).</summary>
    internal static readonly TimeSpan MinimumAttempt = HangfireIndexUpgradeCoordination.SlotAttemptTimeout;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<IDisposable> EnterAsync(string tenantId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var requestId = Guid.NewGuid().ToString("N");
        var started = _time.GetTimestamp();
        var waitLogged = false;
        try
        {
            // Read inside the try: a configuration value the binder cannot convert must not fail the CK import.
            var settings = options.Value;
            if (settings.MaxConcurrent <= 0)
            {
                // Nobody can start an upgrade: nothing to wait for, no access to the job storage.
                return NoHold.Instance;
            }

            if (!settings.CanBuild && coordination.GetActiveJob(tenantId) == null)
            {
                // Only a system administrator's start builds here (production default), and the tenant has no job: the
                // import runs at once and only leaves its yield request, so a job started meanwhile does not begin.
                // First the request, then the second look: a job that checked for requests before this one was set is
                // active by now and is waited for below.
                coordination.RequestYield(tenantId, requestId);
                if (coordination.GetActiveJob(tenantId) == null)
                {
                    return new Announced(this, tenantId, requestId);
                }
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var budget = settings.ImportWaitTimeout - _time.GetElapsedTime(started);
                if (budget <= TimeSpan.Zero)
                {
                    GiveUp(tenantId, requestId, settings.ImportWaitTimeout);
                    return NoHold.Instance;
                }

                coordination.RequestYield(tenantId, requestId);
                budget = settings.ImportWaitTimeout - _time.GetElapsedTime(started);
                if (budget < MinimumAttempt)
                {
                    // An attempt would take at least the storage's minimum lock wait and overrun the budget.
                    GiveUp(tenantId, requestId, settings.ImportWaitTimeout);
                    return NoHold.Instance;
                }

                var (lease, exhausted) = await RunAttempt(() =>
                {
                    // AB#9317: the thread pool may start this delegate late; the budget is re-computed here, so an
                    // attempt never runs on time that is already used up.
                    var remaining = settings.ImportWaitTimeout - _time.GetElapsedTime(started);
                    if (remaining < MinimumAttempt)
                    {
                        return (null, true);
                    }

                    return (coordination.TryAcquireTenant(tenantId,
                        remaining < AttemptTimeout ? remaining : AttemptTimeout), false);
                }, cancellationToken);
                if (exhausted)
                {
                    GiveUp(tenantId, requestId, settings.ImportWaitTimeout);
                    return NoHold.Instance;
                }

                if (lease != null)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        // The caller gave up while the attempt ran: do not hand out the lease.
                        lease.Dispose();
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    if (waitLogged)
                    {
                        logger.LogInformation(
                            "CK import of tenant '{TenantId}' continues after the index upgrade stopped ({WaitedMs} ms)",
                            tenantId, (long)_time.GetElapsedTime(started).TotalMilliseconds);
                    }

                    return new Held(this, tenantId, requestId, lease);
                }

                if (!waitLogged)
                {
                    logger.LogInformation(
                        "CK import of tenant '{TenantId}' waits for the running index upgrade to stop before its next collection",
                        tenantId);
                    waitLogged = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Clear(tenantId, requestId);
            throw;
        }
        catch (Exception e)
        {
            // The coordination is a courtesy to the import: if the job storage cannot be reached or the configuration
            // cannot be read, import as before.
            logger.LogWarning(e, "CK import of tenant '{TenantId}': could not coordinate with the index upgrade",
                tenantId);
            Clear(tenantId, requestId);
            return NoHold.Instance;
        }
    }

    /// <summary>
    ///     Runs one lease attempt aside (the storage call blocks). Tests replace it to start the attempt late, as a busy
    ///     thread pool does (AB#9317).
    /// </summary>
    internal Func<Func<(IDisposable? Lease, bool Exhausted)>, CancellationToken,
        Task<(IDisposable? Lease, bool Exhausted)>> RunAttempt { get; set; } =
        (attempt, cancellationToken) => Task.Run(attempt, cancellationToken);

    /// <summary>How often an import that runs without the tenant lease renews its yield request.</summary>
    internal TimeSpan RenewInterval { get; set; } = IIndexUpgradeCoordination.YieldRequestLifetime / 4;

    private void GiveUp(string tenantId, string requestId, TimeSpan timeout)
    {
        logger.LogWarning(
            "CK import of tenant '{TenantId}' stopped waiting for the index upgrade after {Timeout}; it runs now " +
            "and waits for the tenant's index_update_lock in the engine",
            tenantId, timeout);
        Clear(tenantId, requestId);
    }

    /// <summary>Renews the yield request. A failure never reaches the import; the first one of an import is a warning.</summary>
    private bool TryRenew(string tenantId, string requestId, bool failedBefore)
    {
        try
        {
            coordination.RequestYield(tenantId, requestId);
            return true;
        }
        catch (Exception e)
        {
            logger.Log(failedBefore ? LogLevel.Debug : LogLevel.Warning, e,
                "CK import of tenant '{TenantId}': could not renew the request that holds the index upgrade back; the " +
                "import goes on", tenantId);
            return false;
        }
    }

    private void Clear(string tenantId, string requestId)
    {
        try
        {
            coordination.ClearYield(tenantId, requestId);
        }
        catch (Exception e)
        {
            // The request expires by itself (IIndexUpgradeCoordination.YieldRequestLifetime).
            logger.LogDebug(e, "Could not clear the yield request of tenant '{TenantId}'", tenantId);
        }
    }

    private sealed class Held(CkImportIndexUpgradeGate gate, string tenantId, string requestId, IDisposable lease)
        : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            gate.Clear(tenantId, requestId);
            lease.Dispose();
        }
    }

    /// <summary>
    ///     An import that runs without the tenant lease: its yield request is renewed until it ends. A failed renewal is
    ///     tried again with the next one and never reaches the import.
    /// </summary>
    private sealed class Announced : IDisposable
    {
        private readonly Lock _renewal = new();
        private readonly CkImportIndexUpgradeGate _gate;
        private readonly string _tenantId;
        private readonly string _requestId;
        private readonly ITimer _timer;
        private bool _disposed;
        private bool _renewalFailed;

        public Announced(CkImportIndexUpgradeGate gate, string tenantId, string requestId)
        {
            _gate = gate;
            _tenantId = tenantId;
            _requestId = requestId;
            _timer = gate._time.CreateTimer(_ => Renew(), null, gate.RenewInterval, gate.RenewInterval);
        }

        public void Dispose()
        {
            _timer.Dispose();
            lock (_renewal)
            {
                // A renewal in progress ended; none writes the request again after it was cleared.
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
            }

            _gate.Clear(_tenantId, _requestId);
        }

        private void Renew()
        {
            lock (_renewal)
            {
                if (_disposed)
                {
                    return;
                }

                _renewalFailed |= !_gate.TryRenew(_tenantId, _requestId, _renewalFailed);
            }
        }
    }

    private sealed class NoHold : IDisposable
    {
        public static readonly NoHold Instance = new();

        public void Dispose()
        {
        }
    }
}
