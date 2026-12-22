using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Meshmakers.Octo.Services.Methods;
using Meshmakers.Octo.Services.Methods.Authorization;

namespace Meshmakers.Octo.Backend.BotServices.Methods;

/// <summary>The answer of <see cref="IIndexUpgradeTargetGuard" />.</summary>
/// <param name="TenantId">The tenant the call may act on; the only value a handler uses from here on. Null = refused.</param>
/// <param name="Refusal">The refusal, the same for every refused target; null when allowed</param>
public sealed record IndexUpgradeTarget(string? TenantId, CkMethodFailure? Refusal);

/// <summary>
///     The one check of the <c>targetTenantId</c> of the index upgrade methods. Both handlers call it before anything else
///     and act only on the tenant it returns.
/// </summary>
/// <remarks>
///     <para>
///         🔴 <b>Do not copy this into other methods.</b> The place that opens a method to a parent tenant is its
///         declaration (<c>authorization.allowParentTenantAdministration</c>): visible in the model, a flagged change, checked
///         and recorded by the method runtime. These two methods check a parameter instead only because the key stamps the
///         model with minimum engine 3.5.108, and an older engine cannot load a tenant that holds such a model at all.
///         Adapters with older engines still run, so the key would lock them out of their tenants.
///     </para>
///     <para>
///         The rule is that of the method runtime: a user token (<c>sub</c>) reaches the direct children of its own tenant, a
///         user of the system tenant every tenant (<see cref="ITenantHierarchyReader.IsChildTenantAsync" />, cached, fails
///         closed). A service token never reaches another tenant than that of the call, also not one of a client that may
///         call every tenant. The declared role was judged on the same token before the handler runs.
///     </para>
/// </remarks>
public interface IIndexUpgradeTargetGuard
{
    /// <summary>Resolves the tenant a call acts on.</summary>
    /// <param name="request">The call</param>
    /// <param name="principal">The validated caller</param>
    /// <param name="targetTenantId">The parameter of the call; null or blank = the tenant of the call</param>
    /// <param name="changes">True for a call that changes something: its grant is logged as a warning</param>
    Task<IndexUpgradeTarget> ResolveAsync(CkMethodRequest request, CkMethodPrincipal? principal, string? targetTenantId,
        bool changes);
}

/// <inheritdoc />
public sealed class IndexUpgradeTargetGuard(
    ITenantHierarchyReader tenantHierarchyReader,
    ILogger<IndexUpgradeTargetGuard> logger) : IIndexUpgradeTargetGuard
{
    /// <summary>Event of every call that names another tenant than its own.</summary>
    public static readonly EventId CrossTenantCall = new(970904, "IndexUpgradeCrossTenantCall");

    private const int MaxLoggedTenantLength = 100;

    /// <inheritdoc />
    public async Task<IndexUpgradeTarget> ResolveAsync(CkMethodRequest request, CkMethodPrincipal? principal,
        string? targetTenantId, bool changes)
    {
        ArgumentNullException.ThrowIfNull(request);
        var callTenant = Normalize(request.TenantId);
        var target = string.IsNullOrWhiteSpace(targetTenantId) ? callTenant : Normalize(targetTenantId);
        if (string.Equals(target, callTenant, StringComparison.Ordinal))
        {
            return new IndexUpgradeTarget(callTenant, null);
        }

        var granted = await IsAllowedAsync(principal, callTenant, target);
        // A grant of a change is a warning like the run events: the clusters ship only warnings and above, and the audit
        // event of the call is written in the tenant of the caller and never names the target.
        logger.Log(granted && !changes ? LogLevel.Information : LogLevel.Warning, CrossTenantCall,
            "IndexUpgrade cross-tenant call: {Decision}, method '{MethodId}', client '{ClientId}' of tenant " +
            "'{HomeTenantId}', target tenant '{TargetTenantId}'",
            granted ? "granted" : "refused", request.MethodId,
            RtLoggableCaller.ClientName(principal?.TokenClientId ?? principal?.ClientId),
            Loggable(principal?.TokenTenantId), Loggable(target));
        return granted
            ? new IndexUpgradeTarget(target, null)
            : new IndexUpgradeTarget(null, CkMethodOutcome.Fail(CkMethodErrorCodes.MethodForbidden,
                (CkMethodErrorParameters.MethodId, request.MethodId),
                (CkMethodErrorParameters.Reason, CkMethodAuthorizationErrors.ReasonNotAuthorized)).Failure);
    }

    private async Task<bool> IsAllowedAsync(CkMethodPrincipal? principal, string callTenant, string target)
    {
        // A user token of exactly the tenant of the call. The method runtime refuses every other user token already.
        if (principal is not { IsServiceToken: false } || string.IsNullOrWhiteSpace(principal.SubjectId) ||
            string.IsNullOrWhiteSpace(principal.TokenTenantId) ||
            !string.Equals(Normalize(principal.TokenTenantId), callTenant, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            return await tenantHierarchyReader.IsChildTenantAsync(callTenant, target);
        }
        catch (Exception e)
        {
            // The reader fails closed by contract; one that throws anyway refuses, it never opens the check.
            logger.LogWarning("Index upgrade: the tenant hierarchy could not be read ({ExceptionType}); refused",
                e.GetType().Name);
            return false;
        }
    }

    private static string Normalize(string tenantId) => tenantId.Trim().ToLowerInvariant();

    /// <summary>The target comes from the caller: no control characters, no unbounded text in the log.</summary>
    private static string Loggable(string? tenantId) =>
        string.IsNullOrEmpty(tenantId)
            ? "none"
            : new string(tenantId.Take(MaxLoggedTenantLength).Select(c => char.IsControl(c) ? '?' : c).ToArray());
}
