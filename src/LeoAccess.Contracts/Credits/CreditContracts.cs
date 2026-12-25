using System.Text.Json.Serialization;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;

namespace LeoAccess.Contracts.Credits;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HostCreditTransactionType
{
    ActivationAllocation = 0,
    AdminIssuance = 1,
    CodeRedemption = 2,
    ConnectionConsumption = 3,
    ConnectionReservation = 4,
    ConnectionReservationReleased = 5,
    AdminReversal = 6
}

public sealed record HostCreditTransactionDto(
    Guid Id,
    Guid UserId,
    int Delta,
    int BalanceAfter,
    HostCreditTransactionType TransactionType,
    string Reason,
    string ActorEmail,
    Guid? SessionId,
    Guid? HostDeviceId,
    Guid? CreditCodeId,
    DateTimeOffset CreatedAt,
    string? AdminUsername = null,
    string? Reference = null,
    string? HostDisplayName = null,
    bool IsQueried = false)
{
    [JsonIgnore]
    public string ReferenceDisplay => string.IsNullOrWhiteSpace(Reference) ? "-" : Reference;

    [JsonIgnore]
    public string HostDisplay => string.IsNullOrWhiteSpace(HostDisplayName)
        ? "-"
        : AccountIdentity.DisplayUsername(HostDisplayName);

    [JsonIgnore]
    public string AdminNameDisplay => string.IsNullOrWhiteSpace(AdminUsername ?? ActorEmail)
        ? "SYSTEM"
        : AccountIdentity.DisplayUsername(AdminUsername ?? ActorEmail);

    [JsonIgnore]
    public string QueryDisplay => IsQueried ? "QUERIED" : string.Empty;

    [JsonIgnore]
    public string StatusDisplay => IsQueried ? "Reversed" : "Completed";

    [JsonIgnore]
    public string AmountDisplay => $"{(IsQueried && Delta > 0 ? -Delta : Delta)} Leon";

    [JsonIgnore]
    public string BalanceDisplay => $"{BalanceAfter} Leon";

    [JsonIgnore]
    public string AdminDisplay =>
        string.IsNullOrWhiteSpace(AdminUsername ?? ActorEmail)
            ? "SYSTEM"
            : AccountIdentity.DisplayAccountLabel(AdminUsername ?? ActorEmail);
}

/// <summary>Persistent administrator funding audit row (actual transaction data).</summary>
public sealed record AdminFundingAuditDto(
    Guid Id,
    Guid UserId,
    string Email,
    string? Username,
    int Amount,
    DateTimeOffset CreatedAt,
    string? ActorEmail = null,
    string? ActorUsername = null,
    bool IsReversed = false,
    Guid? ReversalTransactionId = null,
    string? ReversedByEmail = null,
    string? ReversedByUsername = null,
    DateTimeOffset? ReversedAt = null,
    string? Reason = null,
    string? Reference = null)
{
    private DateTimeOffset DisplayStamp => CreatedAt.ToLocalTime();

    [JsonIgnore]
    public string ReferenceDisplay => string.IsNullOrWhiteSpace(Reference) ? "-" : Reference;

    [JsonIgnore]
    public string EmailDisplay => AccountIdentity.DisplayEmail(Email);

    [JsonIgnore]
    public string UsernameDisplay => AccountIdentity.DisplayUsername(Username ?? Email);

    [JsonIgnore]
    public string RecipientDisplay => UsernameDisplay;

    [JsonIgnore]
    public string AdminDisplay => string.IsNullOrWhiteSpace(ActorUsername ?? ActorEmail)
        ? "SYSTEM"
        : AccountIdentity.DisplayAccountLabel(ActorUsername ?? ActorEmail);

    [JsonIgnore]
    public string AmountDisplay => IsReversed
        ? $"{-Math.Abs(Amount)} Leon"
        : $"{Amount} Leon";

    [JsonIgnore]
    public string DateDisplay => DisplayStamp.ToString("dd/MM/yyyy");

    [JsonIgnore]
    public string TimeDisplay => DisplayStamp.ToString("HH:mm:ss");

    [JsonIgnore]
    public string StatusDisplay => IsReversed ? "Reversed" : "Completed";
}

public sealed record HostCreditWalletDto(
    Guid UserId,
    int Balance,
    IReadOnlyList<HostCreditTransactionDto> Transactions);

public sealed record IssueHostCreditsRequestDto(
    int Credits,
    string Reason,
    string? IdempotencyKey = null);

public sealed record IssueHostCreditsResponseDto(
    Guid UserId,
    int CreditsIssued,
    int NewBalance,
    bool EmailNotificationSent,
    HostCreditTransactionDto Transaction);

public sealed record CreateCreditCodeRequestDto(
    int Credits,
    int ExpiresInHours = 168,
    string? Note = null);

public sealed record CreditCodeSummaryDto(
    Guid Id,
    string CodePreview,
    int Credits,
    string IssuedByEmail,
    string? Note,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? RedeemedAt,
    string? RedeemedByEmail,
    bool IsActive);

public sealed record CreditCodeCreatedDto(
    CreditCodeSummaryDto Code,
    string RawCode);

public sealed record RedeemCreditCodeRequestDto(string Code);

public sealed record RedeemCreditCodeResponseDto(
    int CreditsAdded,
    int NewBalance,
    HostCreditTransactionDto Transaction);

public sealed record ControllerAccountDetailDto(
    UserDto Account,
    DateTimeOffset? ActivatedAt,
    string? ActivatedViaKeyPreview,
    int HostCreditBalance,
    IReadOnlyList<DeviceDto> Hosts,
    IReadOnlyList<HostCreditTransactionDto> CreditHistory,
    DateTimeOffset? LastOnlineAt = null,
    bool IsOnline = false);
