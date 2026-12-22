using System.Text.Json.Serialization;
using LeoAccess.Contracts.Permissions;

namespace LeoAccess.Contracts.Authentication;

/// <summary>
/// Canonical two-account role model: Administrator and User. Host is the device participant role.
/// Legacy "Controller" is an alias for User so existing records and source references migrate safely.
/// </summary>
public static class AppRoles
{
    public const string Administrator = "Administrator";
    public const string User = "User";
    public const string Controller = User;
    public const string Host = "Host";

    public static bool IsAdministrator(string? role) =>
        string.Equals(role?.Trim(), Administrator, StringComparison.OrdinalIgnoreCase);

    public static bool IsUser(string? role) =>
        string.Equals(role?.Trim(), User, StringComparison.OrdinalIgnoreCase)
        || string.Equals(role?.Trim(), "Controller", StringComparison.OrdinalIgnoreCase);

    public static bool IsController(string? role) => IsUser(role);

    public static bool IsHost(string? role) =>
        string.Equals(role?.Trim(), Host, StringComparison.OrdinalIgnoreCase);

    public static bool IsAdminEscalationAttempt(string? role)
    {
        var trimmed = role?.Trim();
        return string.Equals(trimmed, Administrator, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Admin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "SuperAdmin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "SystemAdmin", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidUserAccountRole(string? role) =>
        IsAdministrator(role) || IsUser(role);
}

public sealed record AuthStatusDto(
    bool NeedsSetup,
    bool EnvPasscodeMode,
    bool EmailVerificationRequired = true,
    bool EmailDeliveryConfigured = false,
    bool TwoFactorEnforcedOnLogin = false);

public static class AccountCodePolicy
{
    public const int Length = 5;
    public const string PrimaryAdministratorCode = "001AB";
    private const string Letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";

    public static string Generate()
    {
        var digits = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100, 1000);
        Span<char> letters = stackalloc char[2];
        letters[0] = Letters[System.Security.Cryptography.RandomNumberGenerator.GetInt32(Letters.Length)];
        letters[1] = Letters[System.Security.Cryptography.RandomNumberGenerator.GetInt32(Letters.Length)];
        return $"{digits:000}{letters[0]}{letters[1]}";
    }

    public static bool IsValid(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length == Length
        && value[..3].All(char.IsDigit)
        && value[3..].All(c => c is >= 'A' and <= 'Z');
}

public static class AccountIdentity
{
    /// <summary>
    /// Presentation-only username formatting. The stored account identifier is never changed.
    /// </summary>
    public static string DisplayUsername(string? username)
    {
        var value = (username ?? string.Empty).Trim();
        return value.Length == 0 ? string.Empty : value.ToUpperInvariant();
    }

    /// <summary>
    /// Presentation-only email formatting. Only the first displayed character is capitalised;
    /// the canonical, stored email address is never changed.
    /// </summary>
    public static string DisplayEmail(string? email)
    {
        var value = (email ?? string.Empty).Trim();
        if (value.Length == 0)
            return string.Empty;

        var first = char.ToUpperInvariant(value[0]);
        return value.Length == 1 ? first.ToString() : first + value[1..];
    }

    /// <summary>
    /// Presentation-only label for audit actors and admin records: emails follow the email
    /// rule, everything else follows the uppercase username rule.
    /// </summary>
    public static string DisplayAccountLabel(string? value)
    {
        var clean = (value ?? string.Empty).Trim();
        return clean.Contains('@', StringComparison.Ordinal)
            ? DisplayEmail(clean)
            : DisplayUsername(clean);
    }

    public static string DisplayRole(string? role, bool isPrimaryAdministrator = false) =>
        isPrimaryAdministrator
            ? "PRIMARY ADMINISTRATOR"
            : AppRoles.IsAdministrator(role)
                ? "ADMINISTRATOR"
                : "REGULARS";
}

public sealed record AdminSetupRequestDto(
    string Email,
    string DisplayName,
    string Password,
    string? Username = null);

public sealed record LoginRequestDto(
    string Email,
    string Password,
    string? MfaCode = null,
    string? RecoveryCode = null,
    string? ExpectedRole = null,
    string? EmailTwoFactorCode = null,
    Guid? EmailTwoFactorChallengeId = null,
    bool RememberMe = false);

public sealed record ToggleEmailTwoFactorRequestDto(
    bool Enabled,
    string CurrentPassword);

public sealed record ResendEmailTwoFactorRequestDto(
    Guid ChallengeId,
    string Email);

public sealed record UpdateProfileRequestDto(
    string DisplayName,
    string? NewUsername = null);

public sealed record ChangePasswordRequestDto(
    string CurrentPassword,
    string NewPassword,
    string? ConfirmPassword = null,
    string? MfaCode = null,
    string? RecoveryCode = null);

public sealed record RequestEmailChangeRequestDto(
    string NewEmail,
    string CurrentPassword);

public sealed record ConfirmEmailChangeRequestDto(
    string Token);

public sealed record VerifyEmailRequestDto(string Token);

public sealed record VerifyEmailResponseDto(
    bool Verified,
    string Status,
    string Message,
    string? Email = null,
    bool ActivationRequired = false);

public sealed record ResendVerificationRequestDto(string Email);

public sealed record ForgotPasswordRequestDto(string Email);

public sealed record ResetPasswordRequestDto(
    string Token,
    string NewPassword,
    string? ConfirmPassword = null);

public sealed record AuthActionMessageDto(
    bool Accepted,
    string Message,
    string? Code = null,
    int? RetryAfterSeconds = null);

public sealed record AuthErrorResponseDto(
    string Error,
    string Code,
    bool CanResendVerification = false,
    string? Email = null,
    int? RetryAfterSeconds = null);

public sealed record RefreshTokenRequestDto(string RefreshToken);

public sealed record LogoutRequestDto(string? RefreshToken = null);

public sealed record MfaEnrolResponseDto(
    string Base32Secret,
    string OtpAuthUri);

public sealed record MfaVerifyRequestDto(string Code);

public sealed record MfaVerifyResponseDto(
    bool MfaEnabled,
    IReadOnlyList<string> RecoveryCodes);

public sealed record MfaDisableRequestDto(
    string Password,
    string? Code = null,
    string? RecoveryCode = null);

public sealed record MfaRecoveryRegenerateRequestDto(
    string Password,
    string Code);

public sealed record UserDto(
    Guid Id,
    string Email,
    string Role,
    bool MfaEnabled,
    DateTimeOffset CreatedAt,
    bool IsDisabled = false,
    DateTimeOffset? LockoutEnd = null,
    int MaxHostQuota = 0,
    bool EmailVerified = false,
    DateTimeOffset? EmailVerifiedAt = null,
    string? Username = null,
    DateTimeOffset? ActivatedAt = null,
    int HostCreditBalance = 0,
    bool EmailTwoFactorEnabled = false,
    bool IsDeleted = false,
    DateTimeOffset? DeletedAt = null,
    DateTimeOffset? LastOnlineAt = null,
    bool IsPrimaryAdministrator = false,
    string? LastKnownIp = null,
    DevicePermission PermissionCeiling = DevicePermissionBundles.FullStealth,
    DevicePermission PermissionSelection = DevicePermissionBundles.FullStealth,
    string? AccountCode = null,
    DateTimeOffset? LastSeenAt = null,
    bool IsOnline = false)
{
    public string AccountId => string.IsNullOrWhiteSpace(AccountCode) ? Id.ToString() : AccountCode;



    [JsonIgnore]
    public string PresenceDisplay
    {
        get
        {
            if (IsOnline)
                return "Online";
            if (LastSeenAt is not DateTimeOffset lastSeen)
                return "Last seen unknown";
            var offset = TimeSpan.FromHours(1);
            var seen = lastSeen.ToUniversalTime().ToOffset(offset);
            var now = DateTimeOffset.UtcNow.ToOffset(offset);
            var days = (now.Date - seen.Date).Days;
            var clock = seen.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            return days switch
            {
                0 => $"Last seen {clock}",
                1 => $"Last seen Yesterday {clock}",
                > 1 and < 7 => $"Last seen {days} days ago {clock}",
                _ => $"Last seen {seen:dd/MM/yyyy HH:mm}"
            };
        }
    }
    public string DisplayName => AccountIdentity.DisplayUsername(Username ?? Email);
    public string UsernameDisplay => AccountIdentity.DisplayUsername(Username ?? Email);
    public string EmailDisplay => AccountIdentity.DisplayEmail(Email);
    public string StatusDisplay => IsDeleted ? "Deleted" : (IsDisabled ? "Suspended" : "Active");
    public string RoleDisplay => AccountIdentity.DisplayRole(Role, IsPrimaryAdministrator);
    public string LastKnownIpDisplay => string.IsNullOrWhiteSpace(LastKnownIp) ? "Not observed" : LastKnownIp;
}

public sealed record UpdateUserQuotaDto(int MaxHostQuota);

public sealed record RegisterAccountRequestDto(
    string Username,
    string Email,
    string Password,
    string? ConfirmPassword = null,
    string? RegistrationRequestId = null);

public sealed record RegisterAccountResponseDto(
    bool Accepted,
    string Message,
    string? Code = null,
    string? TrackingToken = null,
    string? Email = null,
    DateTimeOffset? TrackingExpiresAt = null,
    DateTimeOffset? ResendAvailableAtUtc = null);

public sealed record RegistrationStatusDto(
    string Status,
    string Message,
    string? Email = null,
    string? Username = null,
    bool EmailVerified = false,
    bool ActivationRequired = false,
    bool Activated = false,
    DateTimeOffset? TrackingExpiresAt = null);

public sealed record UsernameAvailabilityDto(
    bool Available,
    string Message,
    string NormalizedUsername);

public sealed record ActivateUserAccountRequestDto(
    string Email,
    string ActivationKey);

public sealed record ActivateUserAccountResponseDto(
    bool Activated,
    string Email,
    string Username,
    string Message);

public sealed record DeleteUserAccountRequestDto(
    string? Reason = null);

public sealed record DeleteUserAccountResponseDto(
    bool Deleted,
    Guid UserId,
    string Email);

public sealed record SuspendUserAccountRequestDto(
    bool IsDisabled,
    string? Reason = null);

public sealed record CreateActivationKeyRequestDto(
    string TargetRole = AppRoles.User,
    int ExpiresInMinutes = 1440,
    int MaxUses = 1,
    int MaxHostQuota = 10,
    string? AssignedEmail = null,
    string? Note = null,
    int InitialHostCredits = 15);

public sealed record ActivationKeySummaryDto(
    Guid Id,
    string KeyPreview,
    string IssuedByEmail,
    string TargetRole,
    string? AssignedEmail,
    int MaxHostQuota,
    int MaxUses,
    int UsedCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt,
    string? Note,
    bool IsActive,
    int InitialHostCredits = 15);

public sealed record ActivationKeyCreatedDto(
    ActivationKeySummaryDto Key,
    string RawActivationKey);

public sealed record ActivateControllerAccountRequestDto(
    string ActivationKey,
    string Email,
    string DisplayName,
    string Password,
    string? RequestedRole = null,
    string? Username = null);
public sealed record CreateUserRequestDto(
    string Email,
    string DisplayName,
    string Role,
    string Password,
    string? Username = null,
    int InitialHostCredits = 15);

public sealed record UpdateUserRoleDto(string Role);

public sealed record UpdateUserStatusDto(bool IsDisabled);

public sealed record LoginResponseDto(
    Guid UserId,
    string Email,
    string Role,
    string AccessToken,
    DateTimeOffset ExpiresAt,
    string? RefreshToken = null,
    DateTimeOffset? RefreshTokenExpiresAt = null,
    bool MfaEnabled = false,
    bool EmailVerified = true,
    bool EmailVerificationRequired = false,
    string? Message = null,
    string? Username = null,
    DateTimeOffset? ActivatedAt = null,
    int HostCreditBalance = 0,
    bool EmailTwoFactorEnabled = false,
    bool EmailTwoFactorRequired = false,
    Guid? EmailTwoFactorChallengeId = null,
    bool IsPrimaryAdministrator = false,
    string? AccountId = null)
{
    public string DisplayName => AccountIdentity.DisplayUsername(Username);
}

public sealed record AuthenticationEventDto(
    Guid Id,
    string SubjectType,
    string SubjectIdentifier,
    bool Succeeded,
    string FailureReason,
    string RemoteIp,
    DateTimeOffset OccurredAt);

public sealed record DeviceChallengeRequestDto(Guid DeviceId);

public sealed record DeviceChallengeDto(
    Guid DeviceId,
    string NonceBase64,
    DateTimeOffset ExpiresAt);

public sealed record DeviceChallengeResponseDto(
    Guid DeviceId,
    string NonceBase64,
    string SignatureBase64);

public sealed record DeviceAuthResponseDto(
    Guid DeviceId,
    bool IsApproved,
    bool IsRevoked,
    string AccessToken,
    DateTimeOffset ExpiresAt);

public sealed record ReauthenticateRequestDto(
    string Password,
    string? MfaCode = null,
    string? RecoveryCode = null);

public sealed record ReauthenticateResponseDto(
    bool Verified,
    DateTimeOffset ValidUntilUtc,
    string StepUpToken);
