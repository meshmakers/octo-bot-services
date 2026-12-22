using Meshmakers.Octo.Backend.Jobs.IndexUpgrade;
using Meshmakers.Octo.ConstructionKit.Models.System.Bot.Generated.System.Bot.v3;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Services.Methods;
using Meshmakers.Octo.Services.Methods.Authorization;

namespace Meshmakers.Octo.Backend.BotServices.Methods;

/// <summary>
///     Handler of <c>System.Bot/TenantRepository.GetIndexUpgradeState-1</c>: the paging index upgrade of one tenant, read
///     from the index keys, the last-run record and the job storage. Never writes. The method host enforces the role and the
///     tenant of the call before, <see cref="IIndexUpgradeTargetGuard" /> the target.
/// </summary>
public sealed class TenantRepositoryGetIndexUpgradeStateHandler(
    IIndexUpgradeStateReader stateReader,
    IIndexUpgradeTargetGuard targetGuard)
    : ICkMethodHandler<TenantRepositoryGetIndexUpgradeStateParameters, TenantRepositoryGetIndexUpgradeStateResult>
{
    /// <summary><c>JobState</c> of a job that waits for its start or its next try.</summary>
    public const string PendingState = "Pending";

    /// <summary><c>JobState</c> of a job a worker executes.</summary>
    public const string RunningState = "Running";

    /// <summary><c>LegacyCategory</c> when the CK metadata of the tenant could not be read.</summary>
    public const string UnknownCategory = "Unknown";

    /// <inheritdoc />
    public async Task<CkMethodOutcome<TenantRepositoryGetIndexUpgradeStateResult>> HandleAsync(
        CkMethodContext<TenantRepositoryGetIndexUpgradeStateParameters> context, CancellationToken cancellationToken)
    {
        var target = await targetGuard.ResolveAsync(context.Request, context.CallerPrincipal,
            context.Parameters.TargetTenantId, false);
        if (target.TenantId is not { } tenantId)
        {
            return CkMethodOutcome<TenantRepositoryGetIndexUpgradeStateResult>.Fail(target.Refusal!);
        }

        var state = await stateReader.ReadAsync(tenantId, cancellationToken);
        if (state == null)
        {
            return CkMethodOutcome<TenantRepositoryGetIndexUpgradeStateResult>.TargetNotFound();
        }

        var legacyCount = state.Collections.Sum(c => c.LegacyCount);
        return new TenantRepositoryGetIndexUpgradeStateResult
        {
            Value = new RtIndexUpgradeStateResultRecord
            {
                IsUpgraded = legacyCount == 0,
                LegacyIndexCount = legacyCount,
                Collections = RtRecordLists.Of(state.Collections.Select(ToRecord)),
                LastRun = state.LastRun == null ? null : ToRecord(state.LastRun),
                JobId = state.ActiveJob?.JobId,
                JobState = state.ActiveJob == null ? null : state.ActiveJob.IsRunning ? RunningState : PendingState
            }
        };
    }

    private static RtIndexUpgradeCollectionRecord ToRecord(IndexUpgradeCollectionState collection) => new()
    {
        CollectionName = collection.CollectionName,
        IsUpgraded = collection.LegacyCount == 0,
        LegacyIndexCount = collection.LegacyCount,
        UpgradedIndexCount = collection.UpgradedCount,
        LegacyCategory = collection.LegacyCount == 0 ? null : collection.Category?.ToString() ?? UnknownCategory,
        ModelId = collection.ModelId
    };

    private static RtIndexUpgradeLastRunRecord ToRecord(IndexUpgradeRunRecord run) => new()
    {
        Status = run.Status.ToString(),
        Trigger = run.Trigger,
        JobId = run.JobId,
        StartedAt = run.StartedAt,
        EndedAt = run.EndedAt,
        DurationMs = run.DurationMs,
        Error = Cut(run.Error),
        Warning = Cut(run.Warning)
    };

    private static string? Cut(string? text) =>
        text == null || text.Length <= BotJobMethodErrors.MaxMessageLength
            ? text
            : text[..BotJobMethodErrors.MaxMessageLength];
}

/// <summary>
///     Handler of <c>System.Bot/TenantRepository.StartIndexUpgrade-1</c>: enqueues the paging index upgrade of one tenant
///     and answers at once with the job. While the schedule does not build (window closed or switched off) only a
///     system administrator can start (<see cref="IsSystemAdministrator" />).
/// </summary>
public sealed class TenantRepositoryStartIndexUpgradeHandler(
    IIndexUpgradeScheduler scheduler,
    IIndexUpgradeStateReader stateReader,
    IIndexUpgradeTargetGuard targetGuard,
    ISystemContext systemContext,
    ILogger<TenantRepositoryStartIndexUpgradeHandler> logger)
    : ICkMethodHandler<TenantRepositoryStartIndexUpgradeParameters, TenantRepositoryStartIndexUpgradeResult>
{
    /// <summary>Declared error: the window is closed or switched off and the caller is no system administrator.</summary>
    public const string WindowClosed = "INDEX_UPGRADE_WINDOW_CLOSED";

    /// <summary>Declared error: the upgrade is switched off (<c>MaxConcurrent</c> 0).</summary>
    public const string SwitchedOff = "INDEX_UPGRADE_SWITCHED_OFF";

    /// <summary>Reason of <see cref="WindowClosed" />: the window is enabled but not open now.</summary>
    public const string WindowClosedReason = "window-closed";

    /// <summary>Reason of <see cref="WindowClosed" />: the window is not enabled on this installation.</summary>
    public const string WindowSwitchedOffReason = "window-switched-off";

    private const string TenantManagementRole = "TenantManagement";

    /// <inheritdoc />
    public async Task<CkMethodOutcome<TenantRepositoryStartIndexUpgradeResult>> HandleAsync(
        CkMethodContext<TenantRepositoryStartIndexUpgradeParameters> context, CancellationToken cancellationToken)
    {
        var target = await targetGuard.ResolveAsync(context.Request, context.CallerPrincipal,
            context.Parameters.TargetTenantId, true);
        if (target.TenantId is not { } tenantId)
        {
            return CkMethodOutcome<TenantRepositoryStartIndexUpgradeResult>.Fail(target.Refusal!);
        }

        if (!await stateReader.ExistsAsync(tenantId))
        {
            return CkMethodOutcome<TenantRepositoryStartIndexUpgradeResult>.TargetNotFound();
        }

        var isSystemAdministrator = IsSystemAdministrator(context.CallerPrincipal, systemContext.TenantId);
        var start = scheduler.Start(tenantId, isSystemAdministrator);
        switch (start.Outcome)
        {
            case IndexUpgradeStartOutcome.Started:
                logger.LogInformation(
                    "Index upgrade of tenant '{TenantId}' started by an administrator (system administrator: " +
                    "{IsSystemAdministrator}): job {JobId}, new: {IsNew}",
                    tenantId, isSystemAdministrator, start.JobId, start.Created);
                return new TenantRepositoryStartIndexUpgradeResult
                {
                    Value = new RtIndexUpgradeStartResultRecord { JobId = start.JobId!, IsNew = start.Created }
                };
            case IndexUpgradeStartOutcome.SwitchedOff:
                return CkMethodOutcome<TenantRepositoryStartIndexUpgradeResult>.Fail(SwitchedOff);
            default:
                return CkMethodOutcome<TenantRepositoryStartIndexUpgradeResult>.Fail(WindowClosed,
                    (BotJobMethodErrors.ReasonParameter,
                        start.Outcome == IndexUpgradeStartOutcome.WindowSwitchedOff
                            ? WindowSwitchedOffReason
                            : WindowClosedReason));
        }
    }

    /// <summary>
    ///     A system administrator is a user (<c>sub</c>, not a client-credentials token) whose validated token was issued for
    ///     the system tenant and carries <c>TenantManagement</c>. Decided from <c>CallerPrincipal</c> only:
    ///     <c>CkMethodContext.Caller</c> is informational, and <see cref="CkMethodPrincipal.TenantId" /> is the tenant of
    ///     the call, not the one of the caller.
    /// </summary>
    internal static bool IsSystemAdministrator(CkMethodPrincipal? principal, string systemTenantId) =>
        principal is { IsServiceToken: false } &&
        !string.IsNullOrWhiteSpace(principal.SubjectId) &&
        !string.IsNullOrWhiteSpace(principal.TokenTenantId) &&
        string.Equals(principal.TokenTenantId, systemTenantId, StringComparison.OrdinalIgnoreCase) &&
        principal.Roles.Contains(TenantManagementRole, StringComparer.OrdinalIgnoreCase);
}
