using System.Security.Claims;
using Meshmakers.Octo.Backend.BotServices.Configuration;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Services.Infrastructure;

namespace Meshmakers.Octo.Backend.BotServices;

/// <summary>
///     Decides whether a principal may use the tus upload endpoint (<c>{tenantId}/v1/tus-upload</c>).
/// </summary>
/// <remarks>
///     AB#4497. The restore and the archive import need the tenant role <c>TenantManagement</c>
///     (<see cref="BotServiceConstants.TenantJobManagementPolicy" />). AB#10950: the CK/RT model import methods
///     (<c>ImportCk-1</c>, <c>ImportRt-1</c>) need <c>DataModelManagement</c> or <c>TenantManagement</c>, as the REST
///     <c>ImportCk</c> / <c>ImportRt</c> do, and read their file from the same endpoint. So a caller with either role may
///     upload (<see cref="MayUpload" />), but only a caller with <c>TenantManagement</c> may create a restore or archive
///     import upload (<see cref="MayUploadTenantData" />, checked in <c>OnBeforeCreateAsync</c>); the consumers bind the
///     flow again (<c>StagedUploadCheck</c>, <c>StagedUploadPurpose.TenantData</c>). The tus middleware is not an MVC
///     endpoint, so the policy cannot be attached with <c>[Authorize]</c>; the rule lives here.
/// </remarks>
internal static class TusUploadAuthorization
{
    /// <summary>
    ///     <c>true</c> for an authenticated principal with the full-access scope and the tenant role
    ///     <c>TenantManagement</c> or <c>DataModelManagement</c>.
    /// </summary>
    public static bool MayUpload(ClaimsPrincipal? user)
    {
        return HasFullAccess(user) &&
               (BotAuthorizationPolicies.HasTenantRole(user!, CommonConstants.TenantManagementRole) ||
                BotAuthorizationPolicies.HasTenantRole(user!, CommonConstants.DataModelManagementRole));
    }

    /// <summary>
    ///     <c>true</c> for an authenticated principal with the full-access scope and the tenant role
    ///     <c>TenantManagement</c>: it may create restore and archive data import uploads.
    /// </summary>
    public static bool MayUploadTenantData(ClaimsPrincipal? user)
    {
        return HasFullAccess(user) &&
               BotAuthorizationPolicies.HasTenantRole(user!, CommonConstants.TenantManagementRole);
    }

    private static bool HasFullAccess(ClaimsPrincipal? user) =>
        user?.Identity is { IsAuthenticated: true } &&
        user.HasClaim(InfrastructureCommon.ClaimScope, CommonConstants.OctoApiFullAccess);
}
