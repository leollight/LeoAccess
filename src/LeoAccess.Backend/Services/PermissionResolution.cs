using LeoAccess.Contracts.Permissions;
using LeoAccess.Security;

namespace LeoAccess.Backend.Services;

/// <summary>
/// Single permission-resolution path for Controller-facing device views. The
/// session authorizer owns grant/ownership/consent evaluation; this helper also applies
/// the user's global ceiling and selection so every read path clamps identically.
/// </summary>
public static class PermissionResolution
{
    public static DevicePermission Resolve(
        ISessionAuthorisationService sessionAuth,
        string role,
        DevicePermission grantPermissions,
        bool isOwner,
        bool hasExplicitGrantRecord,
        DevicePermission hostConsentedCeiling,
        int? userPermissionCeiling = null,
        int? userPermissionSelection = null)
    {
        var effective = sessionAuth.ResolveEffectivePermissions(
            role,
            grantPermissions,
            isOwner,
            hasExplicitGrantRecord,
            hostConsentedCeiling);

        if (userPermissionCeiling.HasValue && userPermissionSelection.HasValue)
        {
            effective = DevicePermissionGroups.Normalize(
                effective & UserPermissionPolicy.Effective(
                    userPermissionCeiling.Value,
                    userPermissionSelection.Value));
        }
        else
        {
            effective = DevicePermissionGroups.Normalize(effective);
        }

        return effective;
    }

    public static DevicePermission Resolve(
        ISessionAuthorisationService sessionAuth,
        string role,
        DevicePermission grantPermissions,
        bool isOwner,
        bool hasExplicitGrantRecord,
        DevicePermission hostConsentedCeiling,
        DevicePermission? userPermissionCeiling,
        DevicePermission? userPermissionSelection) =>
        Resolve(
            sessionAuth,
            role,
            grantPermissions,
            isOwner,
            hasExplicitGrantRecord,
            hostConsentedCeiling,
            userPermissionCeiling.HasValue ? (int)userPermissionCeiling.Value : null,
            userPermissionSelection.HasValue ? (int)userPermissionSelection.Value : null);
}
