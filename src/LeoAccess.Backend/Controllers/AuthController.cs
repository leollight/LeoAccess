using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Configuration;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController : ControllerBase
{
    private const int MaxFailedLoginAttempts = 5;
    private const int MinEmergencyPasscodeLength = 16;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);
    private static readonly SemaphoreSlim SetupLock = new(1, 1);
    private static readonly SemaphoreSlim ActivationLock = new(1, 1);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> ResendCooldownTracker = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> ForgotPasswordCooldownTracker = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> EmailChangeCooldownTracker = new(StringComparer.OrdinalIgnoreCase);

    private readonly ApplicationDbContext _db;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ITokenService _tokenService;
    private readonly ITotpService _totpService;
    private readonly SecurityOptions _securityOptions;
    private readonly RelayOptions _relayOptions;
    private readonly IEmailSender _emailSender;
    private readonly EmailTemplateService _emailTemplates;
    private readonly EmailNotificationService _emailNotifications;
    private readonly IHostEnvironment _env;
    private readonly IConfiguration _configuration;
    private readonly ControlPlaneNotifier _notifier;
    private readonly LoadedSigningKey _signingKey;
    private readonly HostCreditService _creditService;
    private readonly StepUpGrantService _stepUpGrantService;
    private readonly UserNotificationService _userNotifications;

    public AuthController(
        ApplicationDbContext db,
        IPasswordHasher passwordHasher,
        ITokenService tokenService,
        ITotpService totpService,
        SecurityOptions securityOptions,
        RelayOptions relayOptions,
        IEmailSender emailSender,
        EmailTemplateService emailTemplates,
        EmailNotificationService emailNotifications,
        IHostEnvironment env,
        IConfiguration configuration,
        ControlPlaneNotifier notifier,
        LoadedSigningKey signingKey,
        HostCreditService creditService,
        StepUpGrantService stepUpGrantService,
        UserNotificationService userNotifications)
    {
        _db = db;
        _passwordHasher = passwordHasher;
        _tokenService = tokenService;
        _totpService = totpService;
        _securityOptions = securityOptions;
        _relayOptions = relayOptions;
        _emailSender = emailSender;
        _emailTemplates = emailTemplates;
        _emailNotifications = emailNotifications;
        _env = env;
        _configuration = configuration;
        _notifier = notifier;
        _signingKey = signingKey;
        _creditService = creditService;
        _stepUpGrantService = stepUpGrantService;
        _userNotifications = userNotifications;
    }

    private bool IsEmailVerificationEnforced => !_env.IsDevelopment() || _securityOptions.RequireEmailVerification;
    private bool IsTwoFactorEnforcedOnLogin => false;

    private string? _dummyPasswordHash;

    /// <summary>A valid PBKDF2 hash used only to equalize login timing for unknown accounts.</summary>
    private string DummyPasswordHash =>
        _dummyPasswordHash ??= _passwordHasher.HashPassword(Guid.NewGuid().ToString("N"));

    private string GetOrganisationName() =>
        _configuration["Branding:OrganisationName"]
        ?? Environment.GetEnvironmentVariable("ORGANISATION_NAME")
        ?? "Leo Access";

    private string GetSupportEmail() =>
        _configuration["Branding:SupportEmail"]
        ?? Environment.GetEnvironmentVariable("SUPPORT_EMAIL")
        ?? "support@leoaccess.online";

    private async Task<bool> IsPrimaryAdministratorAsync(UserEntity user, CancellationToken cancellationToken)
    {
        if (!AppRoles.IsAdministrator(user.Role))
            return false;

        var bootstrap = await _db.SystemBootstraps.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Key == "PRIMARY_ADMIN", cancellationToken);
        var configuredEmail = (_configuration["Security:PrimaryAdministratorEmail"]
            ?? "Leoaccess.online@gmail.com").Trim().ToLowerInvariant();
        return (bootstrap is not null && bootstrap.ClaimedByUserId == user.Id)
            || string.Equals(user.Email, configuredEmail, StringComparison.OrdinalIgnoreCase)
            || (bootstrap is not null && string.Equals(user.Email, bootstrap.ClaimedByEmail, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeUsername(string username) => UsernamePolicy.Normalize(username);

    private static bool IsValidUsername(string username) => UsernamePolicy.TryValidate(username, out _, out _);

    private static string ResolveUsernameOrEmailLocalPart(string email)
    {
        var at = email.IndexOf('@');
        return at > 0 ? email[..at] : email;
    }

    private async Task SendRegistrationNotificationsAsync(
        UserEntity user,
        HostCreditTransactionEntity? initialCreditTransaction,
        CancellationToken ct)
    {
        await _userNotifications.CreateAsync(
            user.Id,
            NotificationEventTypes.AccountActivated,
            "Welcome to LEO ACCESS",
            "Your account has been activated. You can now sign in and connect to your Hosts.",
            $"activation:{user.Id:N}",
            "profile",
            ct);
        if (initialCreditTransaction is { Delta: > 0 })
        {
            await _userNotifications.CreateAsync(
                user.Id,
                NotificationEventTypes.LeonCredit,
                "Leon credited",
                $"{initialCreditTransaction.Delta} Leon was credited to your account. New balance: {initialCreditTransaction.BalanceAfter} Leon. {initialCreditTransaction.Reason}",
                $"leon:{initialCreditTransaction.Id:N}",
                "wallet",
                ct);
        }

        var baseUrl = await _emailTemplates.ResolveBaseUrlAsync(Request, ct);
        var now = DateTimeOffset.UtcNow;
        var variables = EmailTemplateCatalog.BuildUserVariables(
            user.DisplayName, user.Username, user.Email, user.Id, baseUrl, GetSupportEmail(), now, user.AccountCode);

        await _emailNotifications.SendAsync(
            new EmailNotificationEvent(
                EmailTemplateKeys.Welcome,
                $"welcome:{user.Id:N}",
                user.Email,
                user.Id,
                variables),
            ct);

        await _emailNotifications.SendAsync(
            new EmailNotificationEvent(
                EmailTemplateKeys.AccountCreated,
                $"account-created:{user.Id:N}",
                user.Email,
                user.Id,
                variables),
            ct);

        if (initialCreditTransaction is { Delta: > 0 })
        {
            var credits = initialCreditTransaction.Delta;
            var fundedVariables = new Dictionary<string, string>(variables, StringComparer.OrdinalIgnoreCase)
            {
                ["amount"] = credits.ToString(),
                ["currency"] = "Leon",
                ["balance"] = initialCreditTransaction.BalanceAfter.ToString(),
                ["previous_balance"] = (initialCreditTransaction.BalanceAfter - credits).ToString(),
                ["transaction_reference"] = initialCreditTransaction.Id.ToString(),
                ["reason"] = initialCreditTransaction.Reason
            };
            await _emailNotifications.SendAsync(
                new EmailNotificationEvent(
                    EmailTemplateKeys.AccountFunded,
                    $"account-funded:{initialCreditTransaction.Id:N}",
                    user.Email,
                    user.Id,
                    fundedVariables),
                ct);
        }
    }

    private async Task SendPasswordResetNotificationAsync(
        UserEntity user,
        Guid resetTokenId,
        string rawResetToken,
        DateTimeOffset expiresAtUtc,
        CancellationToken ct)
    {
        var baseUrl = await _emailTemplates.ResolveBaseUrlAsync(Request, ct);
        if (string.IsNullOrWhiteSpace(baseUrl))
            return;

        var now = DateTimeOffset.UtcNow;
        var variables = EmailTemplateCatalog.BuildUserVariables(
            user.DisplayName, user.Username, user.Email, user.Id, baseUrl, GetSupportEmail(), now, user.AccountCode);
        variables["reset_link"] =
            $"{baseUrl.TrimEnd('/')}/reset-password?token={Uri.EscapeDataString(rawResetToken)}";

        await _emailNotifications.SendAsync(
            new EmailNotificationEvent(
                EmailTemplateKeys.PasswordReset,
                $"password-reset:{resetTokenId:N}",
                user.Email,
                user.Id,
                variables),
            ct);
    }

    private async Task SendPasswordChangedNotificationAsync(
        UserEntity user,
        string dedupeSuffix,
        CancellationToken ct)
    {
        var baseUrl = await _emailTemplates.ResolveBaseUrlAsync(Request, ct);
        var now = DateTimeOffset.UtcNow;
        await _userNotifications.CreateAsync(
            user.Id,
            NotificationEventTypes.PasswordChanged,
            "Password changed",
            $"Your LEO ACCESS password was changed at {now:yyyy-MM-dd HH:mm} UTC.",
            $"password-changed:{user.Id:N}:{dedupeSuffix}",
            "profile",
            ct);
        var variables = EmailTemplateCatalog.BuildUserVariables(
            user.DisplayName, user.Username, user.Email, user.Id, baseUrl, GetSupportEmail(), now, user.AccountCode);

        await _emailNotifications.SendAsync(
            new EmailNotificationEvent(
                EmailTemplateKeys.PasswordChanged,
                $"password-changed:{user.Id:N}:{dedupeSuffix}",
                user.Email,
                user.Id,
                variables),
            ct);
    }

    private async Task SendUsernameChangedNotificationAsync(
        UserEntity user,
        string previousUsername,
        string newUsername,
        Guid auditId,
        CancellationToken ct)
    {
        var baseUrl = await _emailTemplates.ResolveBaseUrlAsync(Request, ct);
        var now = DateTimeOffset.UtcNow;
        var variables = EmailTemplateCatalog.BuildUserVariables(
            user.DisplayName, newUsername, user.Email, user.Id, baseUrl, GetSupportEmail(), now, user.AccountCode);
        variables["previous_username"] = previousUsername;
        variables["new_username"] = newUsername;

        await _userNotifications.CreateAsync(
            user.Id,
            NotificationEventTypes.UsernameChanged,
            "Username changed",
            $"Your LEO ACCESS username changed from {previousUsername} to {newUsername} at {now:yyyy-MM-dd HH:mm} UTC.",
            $"username-changed:{user.Id:N}:{auditId:N}",
            "profile",
            ct);

        await _emailNotifications.SendAsync(
            new EmailNotificationEvent(
                EmailTemplateKeys.UsernameChanged,
                $"username-changed:{user.Id:N}:{auditId:N}",
                user.Email,
                user.Id,
                variables),
            ct);
    }

    [HttpGet("status")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthStatusDto>> GetStatus(CancellationToken cancellationToken)
    {
        var envPasscode = Environment.GetEnvironmentVariable("ADMIN_PASSCODE")?.Trim();
        var hasAdmin = await _db.SystemBootstraps.AnyAsync(b => b.Key == "PRIMARY_ADMIN", cancellationToken)
            || await _db.Users.AnyAsync(u => u.Role == AppRoles.Administrator && !u.IsDisabled, cancellationToken);
        var envPasscodeBootstrap = !hasAdmin && !string.IsNullOrWhiteSpace(envPasscode) && envPasscode.Length >= MinEmergencyPasscodeLength;
        return Ok(new AuthStatusDto(
            NeedsSetup: !envPasscodeBootstrap && !hasAdmin,
            EnvPasscodeMode: envPasscodeBootstrap,
            EmailVerificationRequired: IsEmailVerificationEnforced,
            EmailDeliveryConfigured: _emailSender.IsConfigured,
            TwoFactorEnforcedOnLogin: IsTwoFactorEnforcedOnLogin));
    }

    [HttpGet("username-available")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<UsernameAvailabilityDto>> UsernameAvailable(
        [FromQuery] string? username,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeUsername(username ?? string.Empty);
        if (!IsValidUsername(normalized))
        {
            return Ok(new UsernameAvailabilityDto(
                false,
                "Username must be 3-12 characters and use lowercase letters, numbers, and internal hyphens.",
                normalized));
        }

        var exists = await _db.Users.AnyAsync(
            u => u.Username.ToLower() == normalized,
            cancellationToken);
        return Ok(new UsernameAvailabilityDto(
            !exists,
            exists ? "That username is already taken." : "Username is available.",
            normalized));
    }

    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<RegisterAccountResponseDto>> Register(
        [FromBody] RegisterAccountRequestDto request,
        CancellationToken cancellationToken)
    {
        if (request is null
            || string.IsNullOrWhiteSpace(request.Username)
            || !PasswordPolicyValidator.IsValidEmailFormat(request.Email)
            || string.IsNullOrWhiteSpace(request.Password))
        {
            return BadRequest(new AuthErrorResponseDto(
                "Enter a username, valid email address, password, and password confirmation.",
                "invalid_registration"));
        }

        if (!string.IsNullOrWhiteSpace(request.ConfirmPassword)
            && !string.Equals(request.Password, request.ConfirmPassword, StringComparison.Ordinal))
        {
            return BadRequest(new AuthErrorResponseDto("Passwords do not match.", "password_mismatch"));
        }

        if (string.IsNullOrWhiteSpace(request.ConfirmPassword))
            return BadRequest(new AuthErrorResponseDto("Password confirmation is required.", "password_confirmation_required"));

        if (!PasswordPolicyValidator.TryValidate(request.Password, out var passwordError))
            return BadRequest(new AuthErrorResponseDto(passwordError, "weak_password"));

        var cleanEmail = request.Email.Trim().ToLowerInvariant();
        var cleanUsername = NormalizeUsername(request.Username);
        if (!IsValidUsername(cleanUsername))
        {
            return BadRequest(new AuthErrorResponseDto(
                "Username must be 3-12 characters and use lowercase letters, numbers, and internal hyphens.",
                "invalid_username"));
        }

        var now = DateTimeOffset.UtcNow;
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var requestId = string.IsNullOrWhiteSpace(request.RegistrationRequestId)
            ? Guid.NewGuid().ToString("N")
            : request.RegistrationRequestId.Trim().ToLowerInvariant();
        if (requestId.Length > 128)
            requestId = requestId[..128];

        // A retried registration from the same client resumes the same pending account instead of
        // creating a duplicate. The tracking token is rotated and returned again.
        var existingSession = await _db.RegistrationSessions
            .Include(s => s.User)
            .FirstOrDefaultAsync(s => s.RequestId == requestId, cancellationToken);
        if (existingSession is not null)
        {
            var existingUser = existingSession.User;
            if (existingUser.IsDeleted)
                return Conflict(new AuthErrorResponseDto("This registration can no longer be resumed.", "registration_unavailable"));

            if (existingUser.ActivatedAt is not null)
                return Conflict(new AuthErrorResponseDto("This account is already active. Sign in instead.", "account_already_active"));

            var (rawResumeTracking, resumeTrackingHash) = _tokenService.IssuePrefixedOpaqueToken("REG");
            existingSession.TokenHash = resumeTrackingHash;
            existingSession.CreatedAt = now;
            existingSession.ExpiresAt = now.AddHours(24);
            existingSession.ConsumedAt = null;
            existingSession.LastPolledAt = null;

            var (rawResumeVerifyToken, resumeVerifyHash) = _tokenService.IssuePrefixedOpaqueToken("VER");
            var resumeVerifyExpiresAt = now.AddMinutes(Math.Clamp(_securityOptions.EmailVerificationTokenLifetimeMinutes, 5, 60 * 72));
            _db.EmailVerificationTokens.Add(new EmailVerificationTokenEntity
            {
                Id = Guid.NewGuid(),
                UserId = existingUser.Id,
                TokenHash = resumeVerifyHash,
                CreatedAt = now,
                ExpiresAt = resumeVerifyExpiresAt,
                RequestedFromIp = remoteIp
            });
            await _db.SaveChangesAsync(cancellationToken);

            var resumedEmailSent = await TrySendVerificationEmailAsync(existingUser, rawResumeVerifyToken, resumeVerifyExpiresAt, cancellationToken);
            var resumedResendAvailableAt = now.AddSeconds(
                Math.Clamp(_securityOptions.EmailResendCooldownSeconds, 0, 3600));
            return Ok(new RegisterAccountResponseDto(
                true,
                resumedEmailSent
                    ? "Registration resumed. Check your email for the verification link."
                    : "Registration resumed. Email verification is required, but SMTP delivery is not currently configured on this server.",
                "registration_pending_verification",
                rawResumeTracking,
                existingUser.Email,
                existingSession.ExpiresAt,
                resumedResendAvailableAt));
        }

        if (await _db.Users.AnyAsync(u => u.Email == cleanEmail, cancellationToken))
            return Conflict(new AuthErrorResponseDto("An account with this email address already exists.", "email_exists"));
        if (await _db.Users.AnyAsync(u => u.Username.ToLower() == cleanUsername, cancellationToken))
            return Conflict(new AuthErrorResponseDto("That username is already taken.", "username_taken"));

        var user = new UserEntity
        {
            Id = Guid.NewGuid(),
            Email = cleanEmail,
            Username = cleanUsername,
            PasswordHash = _passwordHasher.HashPassword(request.Password),
            Role = AppRoles.User,
            MfaEnabled = false,
            EmailTwoFactorEnabled = false,
            IsDisabled = false,
            IsDeleted = false,
            EmailVerified = false,
            EmailVerifiedAt = null,
            ActivatedAt = null,
            HostCreditBalance = 0,
            MaxHostQuota = 0,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            CreatedAt = now,
            LastKnownIp = remoteIp
        };

        var (rawVerifyToken, verifyHash) = _tokenService.IssuePrefixedOpaqueToken("VER");
        var verifyExpiresAt = now.AddMinutes(Math.Clamp(_securityOptions.EmailVerificationTokenLifetimeMinutes, 5, 60 * 72));
        var (rawTrackingToken, trackingHash) = _tokenService.IssuePrefixedOpaqueToken("REG");
        var trackingExpiresAt = now.AddHours(24);

        _db.Users.Add(user);
        _db.EmailVerificationTokens.Add(new EmailVerificationTokenEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = verifyHash,
            CreatedAt = now,
            ExpiresAt = verifyExpiresAt,
            RequestedFromIp = remoteIp
        });
        _db.RegistrationSessions.Add(new RegistrationSessionEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = trackingHash,
            RequestId = requestId,
            CreatedAt = now,
            ExpiresAt = trackingExpiresAt
        });
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "UserRegistered",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = $"Registered pending User account '{user.Email}' (Username={user.Username}); email verification required before activation.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            return Conflict(new AuthErrorResponseDto(
                "That username or email address is already registered.",
                "username_or_email_taken"));
        }

        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        var emailSent = await TrySendVerificationEmailAsync(user, rawVerifyToken, verifyExpiresAt, cancellationToken);
        var message = emailSent
            ? $"An email has been sent to {user.Email}. Please verify your email address to continue."
            : "Account created. Email verification is required, but SMTP delivery is not currently configured on this server.";
        return Ok(new RegisterAccountResponseDto(
            true,
            message,
            "registration_pending_verification",
            rawTrackingToken,
            user.Email,
            trackingExpiresAt,
            DateTimeOffset.UtcNow.AddSeconds(
                Math.Clamp(_securityOptions.EmailResendCooldownSeconds, 0, 3600))));
    }

    [HttpGet("registration-status")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<RegistrationStatusDto>> GetRegistrationStatus(
        [FromQuery] string token,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
            return BadRequest(new AuthErrorResponseDto("Registration tracking token is required.", "tracking_token_required"));

        var tokenHash = _tokenService.HashOpaqueToken(token.Trim());
        var session = await _db.RegistrationSessions
            .Include(s => s.User)
            .FirstOrDefaultAsync(s => s.TokenHash == tokenHash, cancellationToken);
        if (session is null)
            return NotFound(new RegistrationStatusDto("unknown", "Registration was not found. Start again or sign in.", null, null, false, false, false));

        var now = DateTimeOffset.UtcNow;
        if (session.ExpiresAt <= now && session.User.ActivatedAt is null)
            return Ok(new RegistrationStatusDto("expired", "Registration tracking expired. Start again or request a new verification email.", session.User.Email, session.User.Username, session.User.EmailVerified, !session.User.EmailVerified, false, session.ExpiresAt));

        session.LastPolledAt = now;
        await _db.SaveChangesAsync(cancellationToken);

        var user = session.User;
        if (user.IsDeleted)
            return Ok(new RegistrationStatusDto("unavailable", "This registration is no longer available.", user.Email, user.Username, false, false, false, session.ExpiresAt));
        if (user.ActivatedAt is not null)
            return Ok(new RegistrationStatusDto("activated", "Account activated. Sign in to continue.", user.Email, user.Username, true, false, true, session.ExpiresAt));
        if (user.EmailVerified)
            return Ok(new RegistrationStatusDto("verified_pending_activation", "Email verified. Enter your activation key.", user.Email, user.Username, true, true, false, session.ExpiresAt));
        return Ok(new RegistrationStatusDto("pending_verification", "Waiting for email verification.", user.Email, user.Username, false, true, false, session.ExpiresAt));
    }

    [HttpPost("activate-account")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<ActivateUserAccountResponseDto>> ActivateUserAccount(
        [FromBody] ActivateUserAccountRequestDto request,
        CancellationToken cancellationToken)
    {
        if (request is null
            || !PasswordPolicyValidator.IsValidEmailFormat(request.Email)
            || string.IsNullOrWhiteSpace(request.ActivationKey))
        {
            return BadRequest(new AuthErrorResponseDto(
                "A valid email address and activation key are required.",
                "invalid_activation"));
        }

        var cleanEmail = request.Email.Trim().ToLowerInvariant();
        var suppliedHash = _tokenService.HashOpaqueToken(request.ActivationKey.Trim());
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var now = DateTimeOffset.UtcNow;

        await ActivationLock.WaitAsync(cancellationToken);
        try
        {
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == cleanEmail, cancellationToken);
            if (user is null || user.IsDeleted)
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("Activation key is invalid.", "activation_key_invalid"));

            if (user.IsDisabled)
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("This account is disabled.", "account_disabled"));

            if (!user.EmailVerified)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto(
                    "Verify your email address before activating your account.",
                    "email_not_verified",
                    CanResendVerification: true,
                    Email: user.Email));
            }

            if (user.ActivatedAt is not null)
                return Conflict(new AuthErrorResponseDto("This account is already active.", "account_already_active"));

            var keyEntity = await _db.ControllerActivationKeys
                .FirstOrDefaultAsync(k => k.KeyHash == suppliedHash, cancellationToken);
            if (keyEntity is null
                || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(suppliedHash),
                    Encoding.UTF8.GetBytes(keyEntity.KeyHash)))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("Activation key is invalid.", "activation_key_invalid"));
            }

            if (keyEntity.RevokedAt is not null)
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("Activation key has been revoked.", "activation_key_revoked"));
            if (keyEntity.ExpiresAt <= now)
                return StatusCode(StatusCodes.Status410Gone, new AuthErrorResponseDto("Activation key has expired.", "activation_key_expired"));
            if (keyEntity.UsedCount >= keyEntity.MaxUses)
                return Conflict(new AuthErrorResponseDto("Activation key usage limit has already been reached.", "activation_key_exhausted"));
            if (!string.Equals(keyEntity.TargetRole, AppRoles.User, StringComparison.Ordinal))
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("Activation key cannot provision this account type.", "activation_key_role_invalid"));
            if (!string.IsNullOrWhiteSpace(keyEntity.AssignedEmail)
                && !string.Equals(keyEntity.AssignedEmail, cleanEmail, StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("This activation key is bound to a different email address.", "activation_key_email_mismatch"));
            }

            if (_db.Database.IsRelational())
            {
                var updated = await _db.ControllerActivationKeys
                    .Where(k => k.Id == keyEntity.Id && k.RevokedAt == null && k.ExpiresAt > now && k.UsedCount < k.MaxUses)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(k => k.UsedCount, k => k.UsedCount + 1)
                        .SetProperty(k => k.LastUsedAt, now),
                        cancellationToken);
                if (updated != 1)
                    return Conflict(new AuthErrorResponseDto("Activation key is no longer available for redemption.", "activation_key_exhausted"));
            }
            else
            {
                keyEntity.UsedCount += 1;
                keyEntity.LastUsedAt = now;
            }

            user.ActivatedAt = now;
            user.ActivatedViaKeyId = keyEntity.Id;
            user.MaxHostQuota = 0;
            user.LastKnownIp = remoteIp;
            var initialCreditTransaction = _creditService.PrepareInitialAllocation(
                user,
                keyEntity.InitialHostCredits,
                $"Initial Leon allocation ({keyEntity.InitialHostCredits}) via activation key {keyEntity.KeyPreview}.",
                keyEntity.IssuedByEmail,
                keyEntity.IssuedByUserId == Guid.Empty ? null : keyEntity.IssuedByUserId,
                now);

            var sessions = await _db.RegistrationSessions
                .Where(s => s.UserId == user.Id && s.ConsumedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var session in sessions)
                session.ConsumedAt = now;

            var audit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "UserAccountActivated",
                ActorUserId = user.Id,
                ActorEmail = user.Email,
                Summary = $"Activated User account {user.Email} using key {keyEntity.KeyPreview} (InitialLeons={user.HostCreditBalance}).",
                OccurredAt = now
            };
            _db.AuditEvents.Add(audit);
            await _db.SaveChangesAsync(cancellationToken);
            await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
            await SendRegistrationNotificationsAsync(user, initialCreditTransaction, cancellationToken);

            return Ok(new ActivateUserAccountResponseDto(
                true,
                user.Email,
                AccountIdentity.DisplayUsername(user.Username),
                "Account activated successfully. Sign in with your email address and password."));
        }
        finally
        {
            ActivationLock.Release();
        }
    }

    [HttpPost("setup")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<LoginResponseDto>> SetupInitialAdmin(
        [FromBody] AdminSetupRequestDto request,
        CancellationToken cancellationToken)
    {
        var envPasscode = Environment.GetEnvironmentVariable("ADMIN_PASSCODE")?.Trim();
        if (!string.IsNullOrWhiteSpace(envPasscode))
            return Conflict(new AuthErrorResponseDto("Administrator passcode bootstrap mode is active; interactive setup is disabled.", "setup_disabled"));

        if (!PasswordPolicyValidator.IsValidEmailFormat(request.Email))
            return BadRequest(new AuthErrorResponseDto("Please enter a valid email address.", "invalid_email"));

        if (!PasswordPolicyValidator.TryValidate(request.Password, out var passwordError))
            return BadRequest(new AuthErrorResponseDto(passwordError, "weak_password"));

        await SetupLock.WaitAsync(cancellationToken);
        try
        {
            var alreadyClaimed = await _db.SystemBootstraps.AnyAsync(b => b.Key == "PRIMARY_ADMIN", cancellationToken)
                || await _db.Users.AnyAsync(u => u.Role == AppRoles.Administrator, cancellationToken);
            if (alreadyClaimed)
                return Conflict(new AuthErrorResponseDto("The initial Administrator account has already been configured. Promote additional Administrators from People & Accounts.", "admin_already_configured"));

            var cleanEmail = request.Email.Trim().ToLowerInvariant();
            if (await _db.Users.AnyAsync(u => u.Email == cleanEmail, cancellationToken))
                return Conflict(new AuthErrorResponseDto("An account with this email already exists.", "email_exists"));

            var now = DateTimeOffset.UtcNow;
            var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var resolvedAdminUsername = UsernamePolicy.FromEmailLocalPart(cleanEmail);
            var user = new UserEntity
            {
                Id = Guid.NewGuid(),
                AccountCode = AccountCodePolicy.PrimaryAdministratorCode,
                Email = cleanEmail,
                Username = resolvedAdminUsername,
                PasswordHash = _passwordHasher.HashPassword(request.Password),
                Role = AppRoles.Administrator,
                MfaEnabled = false,
                EmailTwoFactorEnabled = false,
                IsDisabled = false,
                EmailVerified = false,
                EmailVerifiedAt = null,
                ActivatedAt = now,
                HostCreditBalance = 0,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                CreatedAt = now,
                LastKnownIp = remoteIp
            };

            var (rawVerifyToken, verifyHash) = _tokenService.IssuePrefixedOpaqueToken("VER");
            var verifyExpiresAt = now.AddMinutes(Math.Clamp(_securityOptions.EmailVerificationTokenLifetimeMinutes, 5, 60 * 72));
            var verifyEntity = new EmailVerificationTokenEntity
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                TokenHash = verifyHash,
                CreatedAt = now,
                ExpiresAt = verifyExpiresAt,
                RequestedFromIp = remoteIp
            };

            string? rawRefresh = null;
            DateTimeOffset? refreshExpiresAt = null;
            RefreshTokenEntity? refreshEntity = null;
            if (!IsEmailVerificationEnforced)
            {
                var issued = _tokenService.IssueRefreshToken();
                rawRefresh = issued.RawToken;
                refreshExpiresAt = issued.ExpiresAt;
                refreshEntity = new RefreshTokenEntity
                {
                    Id = Guid.NewGuid(),
                    UserId = user.Id,
                    TokenHash = issued.TokenHash,
                    CreatedAt = now,
                    ExpiresAt = issued.ExpiresAt,
                    CreatedByIp = remoteIp
                };
            }

            if (_db.Database.IsRelational())
            {
                await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
                try
                {
                    if (_db.Database.IsNpgsql())
                    {
                        await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(724918201);", cancellationToken);
                    }

                    var raceClaimed = await _db.SystemBootstraps.AnyAsync(b => b.Key == "PRIMARY_ADMIN", cancellationToken)
                        || await _db.Users.AnyAsync(u => u.Role == AppRoles.Administrator, cancellationToken);
                    if (raceClaimed)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return Conflict(new AuthErrorResponseDto("Administrator account has already been claimed concurrently.", "admin_already_configured"));
                    }

                    _db.SystemBootstraps.Add(new SystemBootstrapEntity
                    {
                        Key = "PRIMARY_ADMIN",
                        ClaimedByUserId = user.Id,
                        ClaimedByEmail = user.Email,
                        ClaimedAt = now
                    });
                    _db.Users.Add(user);
                    _db.EmailVerificationTokens.Add(verifyEntity);
                    if (refreshEntity is not null)
                        _db.RefreshTokens.Add(refreshEntity);
                    _db.AuditEvents.Add(new AuditEventEntity
                    {
                        Id = Guid.NewGuid(),
                        EventType = "AdminClaimed",
                        ActorUserId = user.Id,
                        ActorEmail = user.Email,
                        Summary = "Primary administrator account created during first-run setup (email verification pending).",
                        OccurredAt = now
                    });
                    await _db.SaveChangesAsync(cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                }
                catch (DbUpdateException)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return Conflict(new AuthErrorResponseDto("Administrator account has already been claimed concurrently.", "admin_already_configured"));
                }
            }
            else
            {
                _db.SystemBootstraps.Add(new SystemBootstrapEntity
                {
                    Key = "PRIMARY_ADMIN",
                    ClaimedByUserId = user.Id,
                    ClaimedByEmail = user.Email,
                    ClaimedAt = now
                });
                _db.Users.Add(user);
                _db.EmailVerificationTokens.Add(verifyEntity);
                if (refreshEntity is not null)
                    _db.RefreshTokens.Add(refreshEntity);
                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "AdminClaimed",
                    ActorUserId = user.Id,
                    ActorEmail = user.Email,
                    Summary = "Primary administrator account created during first-run setup (email verification pending).",
                    OccurredAt = now
                });
                try
                {
                    await _db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException)
                {
                    return Conflict(new AuthErrorResponseDto("Administrator account has already been claimed concurrently.", "admin_already_configured"));
                }
            }

            var emailSent = await TrySendVerificationEmailAsync(user, rawVerifyToken, verifyExpiresAt, cancellationToken);

            if (IsEmailVerificationEnforced)
            {
                var msg = emailSent
                    ? "Administrator account created. Please check your email and click the verification link before signing in."
                    : "Administrator account created. Email verification is required before signing in (SMTP delivery is not yet configured on this server).";
                return Created(string.Empty, new LoginResponseDto(
                    user.Id,
                    user.Email,
                    user.Role,
                    AccessToken: string.Empty,
                    ExpiresAt: now,
                    RefreshToken: null,
                    RefreshTokenExpiresAt: null,
                    MfaEnabled: user.MfaEnabled,
                    EmailVerified: false,
                    EmailVerificationRequired: true,
                    Message: msg,
                    Username: user.Username,
                    ActivatedAt: user.ActivatedAt ?? user.CreatedAt,
                    HostCreditBalance: user.HostCreditBalance,
                    EmailTwoFactorEnabled: user.EmailTwoFactorEnabled,
                    IsPrimaryAdministrator: true,
                    AccountId: user.AccountCode));
            }

            var (token, expiresAt, _) = _tokenService.IssueUserToken(user.Id, user.Email, user.Role, user.SecurityStamp);
            return Created(string.Empty, new LoginResponseDto(
                user.Id,
                user.Email,
                user.Role,
                token,
                expiresAt,
                rawRefresh,
                refreshExpiresAt,
                user.MfaEnabled,
                EmailVerified: user.EmailVerified,
                EmailVerificationRequired: false,
                Username: user.Username,
                ActivatedAt: user.ActivatedAt ?? user.CreatedAt,
                HostCreditBalance: user.HostCreditBalance,
                EmailTwoFactorEnabled: user.EmailTwoFactorEnabled,
                IsPrimaryAdministrator: true,
                AccountId: user.AccountCode));
        }
        finally
        {
            SetupLock.Release();
        }
    }

    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<LoginResponseDto>> Login(
        [FromBody] LoginRequestDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password))
            return BadRequest(new AuthErrorResponseDto("Please enter your username, email address, or account ID and password.", "missing_credentials"));

        var loginIdentifier = request.Email.Trim();
        if (loginIdentifier.Contains('@') && !PasswordPolicyValidator.IsValidEmailFormat(loginIdentifier))
            return BadRequest(new AuthErrorResponseDto("Please enter a valid email address.", "invalid_email"));

        var cleanEmail = loginIdentifier.ToLowerInvariant();
        var upperIdentifier = loginIdentifier.ToUpperInvariant();
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var now = DateTimeOffset.UtcNow;

        var user = await _db.Users
            .Include(u => u.Mfa)
            .FirstOrDefaultAsync(
                u => u.Email == cleanEmail
                     || u.Username == cleanEmail
                     || u.AccountCode == upperIdentifier,
                cancellationToken);

        if (user is not null
            && ((user.LockoutEnd is DateTimeOffset expiredLockout && expiredLockout <= now)
                || (user.LockoutEnd is null && user.FailedLoginCount >= MaxFailedLoginAttempts)))
        {
            // Start a fresh five-attempt window after a previous lockout expires. Without
            // this reset, a single new failure immediately re-locked the account because
            // the old failure count was still at the threshold.
            user.LockoutEnd = null;
            user.FailedLoginCount = 0;
        }

        if (user is not null && user.LockoutEnd is DateTimeOffset lockoutEnd && lockoutEnd > now)
        {
            _db.AuthenticationEvents.Add(new AuthenticationEventEntity
            {
                Id = Guid.NewGuid(),
                SubjectType = "User",
                SubjectIdentifier = cleanEmail,
                Succeeded = false,
                FailureReason = $"Account temporarily locked until {lockoutEnd:O}.",
                RemoteIp = remoteIp,
                OccurredAt = now
            });
            _db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "AuthLockoutRejected",
                ActorUserId = user.Id,
                ActorEmail = cleanEmail,
                Summary = $"Rejected sign-in for locked-out account {cleanEmail} from {remoteIp}.",
                OccurredAt = now
            });
            await _db.SaveChangesAsync(cancellationToken);
            return StatusCode(StatusCodes.Status429TooManyRequests, new AuthErrorResponseDto(
                "This account is temporarily locked due to too many failed sign-in attempts. Wait a few minutes or reset your password.",
                "account_locked"));
        }

        // Check controlled emergency/bootstrap ADMIN_PASSCODE path only if valid, non-expired, and explicitly allowed.
        var emergencyResult = await TryEvaluateEmergencyPasscodeLoginAsync(request, user, cleanEmail, remoteIp, now, cancellationToken);
        if (emergencyResult.Handled)
            return emergencyResult.Response!;

        if (user is null)
        {
            // Equalize timing with the real-user path so account existence cannot be probed.
            _ = _passwordHasher.VerifyPassword(request.Password, DummyPasswordHash);
            await RecordFailedUserAttemptAsync(null, cleanEmail, remoteIp, "Unknown account.", now, cancellationToken);
            return Unauthorized(new AuthErrorResponseDto(
                "We couldn't sign you in with those details. Check your username, email address, account ID, and password, or use Forgot password.",
                "invalid_credentials"));
        }

        if (!_passwordHasher.VerifyPassword(request.Password, user.PasswordHash))
        {
            await RecordFailedUserAttemptAsync(user, cleanEmail, remoteIp, "Invalid password.", now, cancellationToken);
            return Unauthorized(new AuthErrorResponseDto(
                "We couldn't sign you in with those details. Check your username, email address, account ID, and password, or use Forgot password.",
                "invalid_credentials"));
        }

        if (user.IsDisabled || user.IsDeleted)
        {
            await RecordFailedUserAttemptAsync(user, cleanEmail, remoteIp, "Account is disabled.", now, cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto(
                "This account has been disabled or removed. Contact your Administrator for assistance.",
                "account_disabled"));
        }

        if (IsEmailVerificationEnforced && !user.EmailVerified)
        {
            _db.AuthenticationEvents.Add(new AuthenticationEventEntity
            {
                Id = Guid.NewGuid(),
                SubjectType = "User",
                SubjectIdentifier = cleanEmail,
                Succeeded = false,
                FailureReason = "Email address is not verified.",
                RemoteIp = remoteIp,
                OccurredAt = now
            });
            _db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "AuthBlockedUnverifiedEmail",
                ActorUserId = user.Id,
                ActorEmail = cleanEmail,
                Summary = $"Blocked sign-in for unverified account {cleanEmail} from {remoteIp}.",
                OccurredAt = now
            });
            await _db.SaveChangesAsync(cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto(
                "Please verify your email address before signing in. Check your inbox for the verification link or click Resend Verification Email.",
                "email_not_verified",
                CanResendVerification: true,
                Email: user.Email));
        }

        if (user.ActivatedAt is null)
        {
            _db.AuthenticationEvents.Add(new AuthenticationEventEntity
            {
                Id = Guid.NewGuid(),
                SubjectType = "User",
                SubjectIdentifier = cleanEmail,
                Succeeded = false,
                FailureReason = "Account has not been activated with an Administrator-issued activation key.",
                RemoteIp = remoteIp,
                OccurredAt = now
            });
            _db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "AuthBlockedPendingActivation",
                ActorUserId = user.Id,
                ActorEmail = cleanEmail,
                Summary = $"Blocked sign-in for pending-activation account {cleanEmail} from {remoteIp}.",
                OccurredAt = now
            });
            await _db.SaveChangesAsync(cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto(
                "Your email is verified. Enter your Administrator-issued activation key to activate your account before signing in.",
                "activation_required",
                Email: user.Email));
        }

        if (IsTwoFactorEnforcedOnLogin && user.MfaEnabled && user.Mfa is { IsVerified: true })
        {
            var mfaPassed = await VerifyUserMfaOrRecoveryCodeAsync(user, request.MfaCode, request.RecoveryCode, now, cancellationToken);
            if (!mfaPassed)
            {
                await RecordFailedUserAttemptAsync(user, cleanEmail, remoteIp, "Missing or invalid TOTP MFA or recovery code.", now, cancellationToken);
                return Unauthorized(new { error = "Valid 6-digit MFA code or unused recovery code is required.", code = "mfa_required", mfaRequired = true });
            }
        }

        // Two-factor authentication is intentionally no longer part of the LEO ACCESS UI/workflow.
        // Existing email-2FA flags are ignored during sign-in to preserve backward compatibility without
        // reintroducing the retired challenge flow.

        if (!string.IsNullOrWhiteSpace(request.ExpectedRole))
        {
            var expected = request.ExpectedRole.Trim();
            if (!AppRoles.IsValidUserAccountRole(expected))
            {
                return BadRequest(new AuthErrorResponseDto(
                    "Invalid sign-in portal role requested.",
                    "invalid_portal_role"));
            }

            if (!string.Equals(user.Role, expected, StringComparison.OrdinalIgnoreCase))
            {
                _db.AuthenticationEvents.Add(new AuthenticationEventEntity
                {
                    Id = Guid.NewGuid(),
                    SubjectType = "User",
                    SubjectIdentifier = cleanEmail,
                    Succeeded = false,
                    FailureReason = $"Portal role mismatch (attempted '{expected}' portal with '{user.Role}' account).",
                    RemoteIp = remoteIp,
                    OccurredAt = now
                });
                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "AuthPortalRoleMismatch",
                    ActorUserId = user.Id,
                    ActorEmail = cleanEmail,
                    Summary = $"Blocked sign-in for '{cleanEmail}' ({user.Role}) on '{expected}' portal from {remoteIp}.",
                    OccurredAt = now
                });
                await _db.SaveChangesAsync(cancellationToken);

                var wrongPortalMessage = AppRoles.IsAdministrator(expected)
                    ? "This account is not authorised for the Administrator portal. Please sign in through the User sign-in."
                    : "This is an Administrator account. Please sign in through the Administrator portal.";
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto(wrongPortalMessage, "wrong_portal_role"));
            }
        }

        return await IssueSuccessfulLoginResponseAsync(user, remoteIp, now, isEmergencyPasscode: false, cancellationToken);
    }

    [HttpPost("verify-email")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<VerifyEmailResponseDto>> VerifyEmail(
        [FromBody] VerifyEmailRequestDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Token) || request.Token.Trim().StartsWith("EMC.", StringComparison.Ordinal))
            return BadRequest(new VerifyEmailResponseDto(false, "invalid", "Verification token is required."));

        var tokenHash = _tokenService.HashOpaqueToken(request.Token);
        var record = await _db.EmailVerificationTokens
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, cancellationToken);

        if (record is null)
            return BadRequest(new VerifyEmailResponseDto(false, "invalid", "This verification link is invalid. Request a new verification email from LeoAccess."));

        if (record.ConsumedAt is not null)
        {
            var usedMsg = record.User.EmailVerified
                ? "This verification link has already been used and your email is verified. You can sign in now."
                : "This verification link has already been used.";
            return Conflict(new VerifyEmailResponseDto(false, "already_used", usedMsg, record.User.Email));
        }

        var now = DateTimeOffset.UtcNow;
        if (record.InvalidatedAt is not null || record.ExpiresAt <= now)
            return StatusCode(StatusCodes.Status410Gone, new VerifyEmailResponseDto(false, "expired", "This verification link has expired. Request a new verification email from LeoAccess.", record.User.Email));

        record.ConsumedAt = now;
        record.User.EmailVerified = true;
        record.User.EmailVerifiedAt ??= now;

        var otherTokens = await _db.EmailVerificationTokens
            .Where(t => t.UserId == record.UserId && t.Id != record.Id && t.ConsumedAt == null && t.InvalidatedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var other in otherTokens)
            other.InvalidatedAt = now;

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "EmailVerified",
            ActorUserId = record.UserId,
            ActorEmail = record.User.Email,
            Summary = $"User '{record.User.Email}' verified email address.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        var activationRequired = record.User.ActivatedAt is null;
        var message = activationRequired
            ? "Your email address is verified. Enter your Administrator-issued activation key to activate your account."
            : "Your email address has been verified. You can now sign in to LEO ACCESS.";
        return Ok(new VerifyEmailResponseDto(
            true,
            activationRequired ? "verified_pending_activation" : "verified",
            message,
            record.User.Email,
            ActivationRequired: activationRequired));
    }

    [HttpPost("resend-verification")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<AuthActionMessageDto>> ResendVerificationEmail(
        [FromBody] ResendVerificationRequestDto request,
        CancellationToken cancellationToken)
    {
        if (!PasswordPolicyValidator.IsValidEmailFormat(request.Email))
            return BadRequest(new AuthErrorResponseDto("Please enter a valid email address.", "invalid_email"));

        var cleanEmail = request.Email.Trim().ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var cooldown = TimeSpan.FromSeconds(Math.Clamp(_securityOptions.EmailResendCooldownSeconds, 0, 3600));

        if (cooldown > TimeSpan.Zero && !TryAcquireCooldown(ResendCooldownTracker, $"{remoteIp}:{cleanEmail}", now, cooldown))
        {
            Response.Headers.RetryAfter = ((int)Math.Ceiling(cooldown.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status429TooManyRequests, new AuthErrorResponseDto(
                "Please wait a moment before requesting another verification email.",
                "rate_limited",
                RetryAfterSeconds: (int)Math.Ceiling(cooldown.TotalSeconds)));
        }

        const string genericMessage = "If an unverified account exists for that email address, a new verification email has been sent.";
        var retryAfterSeconds = (int)Math.Ceiling(cooldown.TotalSeconds);
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == cleanEmail, cancellationToken);
        if (user is null || user.IsDisabled || user.EmailVerified)
            return Ok(new AuthActionMessageDto(true, genericMessage, "verification_resend_accepted", retryAfterSeconds));

        var openTokens = await _db.EmailVerificationTokens
            .Where(t => t.UserId == user.Id && t.ConsumedAt == null && t.InvalidatedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var open in openTokens)
            open.InvalidatedAt = now;

        var (rawVerifyToken, verifyHash) = _tokenService.IssuePrefixedOpaqueToken("VER");
        var verifyExpiresAt = now.AddMinutes(Math.Clamp(_securityOptions.EmailVerificationTokenLifetimeMinutes, 5, 60 * 72));
        _db.EmailVerificationTokens.Add(new EmailVerificationTokenEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = verifyHash,
            CreatedAt = now,
            ExpiresAt = verifyExpiresAt,
            RequestedFromIp = remoteIp
        });
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "EmailVerificationResent",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = $"Issued fresh single-use email verification token for '{user.Email}' from {remoteIp}.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        await TrySendVerificationEmailAsync(user, rawVerifyToken, verifyExpiresAt, cancellationToken);
        return Ok(new AuthActionMessageDto(true, genericMessage, "verification_resend_accepted", retryAfterSeconds));
    }

    [HttpPost("forgot-password")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<AuthActionMessageDto>> ForgotPassword(
        [FromBody] ForgotPasswordRequestDto request,
        CancellationToken cancellationToken)
    {
        var identifier = (request.Email ?? string.Empty).Trim();
        if (identifier.Length == 0)
            return BadRequest(new AuthErrorResponseDto("Enter your account email address or username.", "invalid_identifier"));

        var lookup = identifier.ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var cooldown = TimeSpan.FromSeconds(Math.Clamp(_securityOptions.ForgotPasswordCooldownSeconds, 0, 3600));

        if (cooldown > TimeSpan.Zero && !TryAcquireCooldown(ForgotPasswordCooldownTracker, $"{remoteIp}:{lookup}", now, cooldown))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new AuthErrorResponseDto(
                "Please wait a moment before requesting another password reset email.",
                "rate_limited"));
        }

        const string genericMessage = "If an account exists for that email address or username, we have sent instructions to the registered inbox.";
        var user = await _db.Users.FirstOrDefaultAsync(
            u => !u.IsDeleted && (u.Email == lookup || u.Username == lookup),
            cancellationToken);
        if (user is null || user.IsDisabled)
            return Ok(new AuthActionMessageDto(true, genericMessage, "forgot_password_accepted"));

        // Never bypass email verification via Forgot Password: guide unverified accounts to verify their email first.
        if (IsEmailVerificationEnforced && !user.EmailVerified)
        {
            var oldVerifyTokens = await _db.EmailVerificationTokens
                .Where(t => t.UserId == user.Id && t.ConsumedAt == null && t.InvalidatedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var old in oldVerifyTokens)
                old.InvalidatedAt = now;

            var (rawVerify, verifyHash) = _tokenService.IssuePrefixedOpaqueToken("VER");
            var verifyExpiresAt = now.AddMinutes(Math.Clamp(_securityOptions.EmailVerificationTokenLifetimeMinutes, 5, 60 * 72));
            _db.EmailVerificationTokens.Add(new EmailVerificationTokenEntity
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                TokenHash = verifyHash,
                CreatedAt = now,
                ExpiresAt = verifyExpiresAt,
                RequestedFromIp = remoteIp
            });
            _db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "PasswordResetDeferredUnverified",
                ActorUserId = user.Id,
                ActorEmail = user.Email,
                Summary = $"Password reset requested for unverified account '{user.Email}' from {remoteIp}; sent email verification reminder instead.",
                OccurredAt = now
            });
            await _db.SaveChangesAsync(cancellationToken);

            await TrySendVerificationEmailAsync(user, rawVerify, verifyExpiresAt, cancellationToken);

            return Ok(new AuthActionMessageDto(true, genericMessage, "forgot_password_accepted"));
        }

        var oldResetTokens = await _db.PasswordResetTokens
            .Where(t => t.UserId == user.Id && t.ConsumedAt == null && t.InvalidatedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var old in oldResetTokens)
            old.InvalidatedAt = now;

        var (rawResetToken, resetHash) = _tokenService.IssuePrefixedOpaqueToken("RST");
        var resetExpiresAt = now.AddMinutes(Math.Clamp(_securityOptions.PasswordResetTokenLifetimeMinutes, 5, 240));
        _db.PasswordResetTokens.Add(new PasswordResetTokenEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = resetHash,
            CreatedAt = now,
            ExpiresAt = resetExpiresAt,
            RequestedFromIp = remoteIp
        });
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "PasswordResetRequested",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = $"Password reset link requested for '{user.Email}' from {remoteIp} (expires {resetExpiresAt:O}).",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        await SendPasswordResetNotificationAsync(
            user,
            audit.Id,
            rawResetToken,
            resetExpiresAt,
            cancellationToken);

        return Ok(new AuthActionMessageDto(true, genericMessage, "forgot_password_accepted"));
    }

    [HttpPost("reset-password")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<AuthActionMessageDto>> ResetPassword(
        [FromBody] ResetPasswordRequestDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Token))
            return BadRequest(new AuthErrorResponseDto("Password reset token is required.", "reset_token_invalid"));

        if (!PasswordPolicyValidator.TryValidate(request.NewPassword, out var policyError))
            return BadRequest(new AuthErrorResponseDto(policyError, "weak_password"));

        if (request.ConfirmPassword is not null && !string.Equals(request.NewPassword, request.ConfirmPassword, StringComparison.Ordinal))
            return BadRequest(new AuthErrorResponseDto("Passwords do not match.", "password_mismatch"));

        var tokenHash = _tokenService.HashOpaqueToken(request.Token);
        var record = await _db.PasswordResetTokens
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, cancellationToken);

        if (record is null)
            return BadRequest(new AuthErrorResponseDto("This password reset link is invalid. Request a new link from Forgot password.", "reset_token_invalid"));

        if (record.ConsumedAt is not null)
            return Conflict(new AuthErrorResponseDto("This password reset link has already been used. Request a new link if you need to change your password again.", "reset_token_used"));

        var now = DateTimeOffset.UtcNow;
        if (record.InvalidatedAt is not null || record.ExpiresAt <= now)
            return StatusCode(StatusCodes.Status410Gone, new AuthErrorResponseDto("This password reset link has expired. Request a new link from Forgot password.", "reset_token_expired"));

        if (record.User.IsDisabled)
            return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("This account has been disabled. Contact your Administrator for assistance.", "account_disabled"));

        if (IsEmailVerificationEnforced && !record.User.EmailVerified)
            return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("Please verify your email address before resetting your password.", "email_not_verified", CanResendVerification: true, Email: record.User.Email));

        record.ConsumedAt = now;
        record.User.PasswordHash = _passwordHasher.HashPassword(request.NewPassword);
        record.User.LockoutEnd = null;
        record.User.FailedLoginCount = 0;
        record.User.SecurityStamp = Guid.NewGuid().ToString("N");

        var activeRefreshTokens = await _db.RefreshTokens
            .Where(t => t.UserId == record.UserId && t.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var rt in activeRefreshTokens)
            rt.RevokedAt = now;

        var otherOpenResets = await _db.PasswordResetTokens
            .Where(t => t.UserId == record.UserId && t.Id != record.Id && t.ConsumedAt == null && t.InvalidatedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var other in otherOpenResets)
            other.InvalidatedAt = now;

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "PasswordResetCompleted",
            ActorUserId = record.UserId,
            ActorEmail = record.User.Email,
            Summary = $"Completed password reset for '{record.User.Email}'; rotated session security stamp and revoked {activeRefreshTokens.Count} active refresh token(s).",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        await SendPasswordChangedNotificationAsync(record.User, $"reset:{audit.Id:N}", cancellationToken);

        return Ok(new AuthActionMessageDto(
            true,
            "Your password has been updated and all existing sessions have been signed out. You can now sign in with your new password.",
            "password_reset_completed"));
    }

    [HttpPost("activate-controller")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<LoginResponseDto>> ActivateControllerAccount(
        [FromBody] ActivateControllerAccountRequestDto request,
        CancellationToken cancellationToken)
    {
        if (Request.Query.ContainsKey("activationKey") || Request.Query.ContainsKey("key"))
        {
            return BadRequest(new AuthErrorResponseDto("Activation keys must be submitted in the request body and never in URL query parameters.", "invalid_request"));
        }

        if (!string.IsNullOrWhiteSpace(request.RequestedRole))
        {
            if (AppRoles.IsAdminEscalationAttempt(request.RequestedRole))
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("Activation keys cannot grant Administrator privileges.", "admin_escalation_denied"));
            if (!AppRoles.IsController(request.RequestedRole))
                return BadRequest(new AuthErrorResponseDto("User activation may only provision the 'User' role.", "invalid_role"));
        }

        if (string.IsNullOrWhiteSpace(request.ActivationKey)
            || !PasswordPolicyValidator.IsValidEmailFormat(request.Email)
            || string.IsNullOrWhiteSpace(request.DisplayName)
            || !PasswordPolicyValidator.TryValidate(request.Password, out var passErr))
        {
            var errMsg = !PasswordPolicyValidator.TryValidate(request.Password, out passErr)
                ? passErr
                : "Valid activation key, email address, display name, and password are required.";
            return BadRequest(new AuthErrorResponseDto(errMsg, "invalid_request"));
        }

        var cleanEmail = request.Email.Trim().ToLowerInvariant();
        var cleanDisplayName = request.DisplayName.Trim();
        if (cleanDisplayName.Length > 128)
            cleanDisplayName = cleanDisplayName[..128];

        var suppliedHash = _tokenService.HashOpaqueToken(request.ActivationKey.Trim());
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var now = DateTimeOffset.UtcNow;

        UserEntity createdUser;
        ControllerActivationKeyEntity redeemedKey;
        HostCreditTransactionEntity? initialCreditTransaction = null;
        var (rawVerifyToken, verifyHash) = _tokenService.IssuePrefixedOpaqueToken("VER");
        var verifyExpiresAt = now.AddMinutes(Math.Clamp(_securityOptions.EmailVerificationTokenLifetimeMinutes, 5, 60 * 72));

        await ActivationLock.WaitAsync(cancellationToken);
        try
        {
            var keyEntity = await _db.ControllerActivationKeys
                .FirstOrDefaultAsync(k => k.KeyHash == suppliedHash, cancellationToken);

            if (keyEntity is null
                || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(suppliedHash),
                    Encoding.UTF8.GetBytes(keyEntity.KeyHash)))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("Activation key is invalid.", "activation_key_invalid"));
            }

            if (keyEntity.RevokedAt is not null)
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("Activation key has been revoked.", "activation_key_revoked"));

            if (keyEntity.ExpiresAt <= now)
                return StatusCode(StatusCodes.Status410Gone, new AuthErrorResponseDto("Activation key has expired.", "activation_key_expired"));

            if (keyEntity.UsedCount >= keyEntity.MaxUses)
                return Conflict(new AuthErrorResponseDto("Activation key usage limit has already been reached.", "activation_key_exhausted"));

            if (!string.IsNullOrWhiteSpace(keyEntity.AssignedEmail)
                && !string.Equals(keyEntity.AssignedEmail, cleanEmail, StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("This activation key is bound to a different email address.", "activation_key_email_mismatch"));
            }

            if (!string.Equals(keyEntity.TargetRole, AppRoles.Controller, StringComparison.Ordinal))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto("Activation keys may only provision User accounts and can never grant Administrator privileges.", "admin_escalation_denied"));
            }

            if (await _db.Users.AnyAsync(u => u.Email == cleanEmail, cancellationToken))
            {
                return Conflict(new AuthErrorResponseDto("An account with this email already exists.", "email_exists"));
            }

            if (_db.Database.IsRelational())
            {
                var updated = await _db.ControllerActivationKeys
                    .Where(k => k.Id == keyEntity.Id && k.RevokedAt == null && k.ExpiresAt > now && k.UsedCount < k.MaxUses)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(k => k.UsedCount, k => k.UsedCount + 1)
                        .SetProperty(k => k.LastUsedAt, now),
                        cancellationToken);
                if (updated != 1)
                    return Conflict(new AuthErrorResponseDto("Activation key is no longer available for redemption.", "activation_key_exhausted"));
            }
            else
            {
                keyEntity.UsedCount += 1;
                keyEntity.LastUsedAt = now;
            }

            redeemedKey = keyEntity;
            var resolvedUsername = string.IsNullOrWhiteSpace(request.Username)
                ? UsernamePolicy.FromEmailLocalPart(cleanEmail)
                : UsernamePolicy.Normalize(request.Username);
            if (!UsernamePolicy.TryValidate(resolvedUsername, out resolvedUsername, out var usernameError))
                return BadRequest(new AuthErrorResponseDto(usernameError, "invalid_username"));

            if (await _db.Users.AnyAsync(u => u.Username.ToLower() == resolvedUsername, cancellationToken))
                return Conflict(new AuthErrorResponseDto("That username is already taken.", "username_taken"));

            createdUser = new UserEntity
            {
                Id = Guid.NewGuid(),
                Email = cleanEmail,
                Username = resolvedUsername,
                PasswordHash = _passwordHasher.HashPassword(request.Password),
                Role = AppRoles.Controller,
                MaxHostQuota = 0,
                HostCreditBalance = 0,
                ActivatedViaKeyId = keyEntity.Id,
                ActivatedAt = now,
                MfaEnabled = false,
                EmailTwoFactorEnabled = false,
                IsDisabled = false,
                EmailVerified = false,
                EmailVerifiedAt = null,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                CreatedAt = now,
                LastKnownIp = remoteIp
            };

            _db.Users.Add(createdUser);
            initialCreditTransaction = _creditService.PrepareInitialAllocation(
                createdUser,
                redeemedKey.InitialHostCredits,
                $"Initial Leon allocation ({redeemedKey.InitialHostCredits}) via activation key {redeemedKey.KeyPreview}.",
                redeemedKey.IssuedByEmail,
                redeemedKey.IssuedByUserId == Guid.Empty ? null : redeemedKey.IssuedByUserId,
                now);
            _db.EmailVerificationTokens.Add(new EmailVerificationTokenEntity
            {
                Id = Guid.NewGuid(),
                UserId = createdUser.Id,
                TokenHash = verifyHash,
                CreatedAt = now,
                ExpiresAt = verifyExpiresAt,
                RequestedFromIp = remoteIp
            });
            _db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "UserAccountActivated",
                ActorUserId = createdUser.Id,
                ActorEmail = createdUser.Email,
                Summary = $"Activated {createdUser.Role} User account {createdUser.Email} (Username={createdUser.Username}) using key {redeemedKey.KeyPreview} (Quota={createdUser.MaxHostQuota}, InitialCredits={createdUser.HostCreditBalance}, EmailVerified=false).",
                OccurredAt = now
            });
            await _db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            ActivationLock.Release();
        }

        var emailSent = await TrySendVerificationEmailAsync(createdUser, rawVerifyToken, verifyExpiresAt, cancellationToken);
        await SendRegistrationNotificationsAsync(createdUser, initialCreditTransaction, cancellationToken);

        if (IsEmailVerificationEnforced)
        {
            var msg = emailSent
                ? "User account created. Check your email and verify your address before signing in."
                : "User account created. Email verification is required before signing in.";
            return Created(string.Empty, new LoginResponseDto(
                createdUser.Id,
                createdUser.Email,
                createdUser.Role,
                AccessToken: string.Empty,
                ExpiresAt: now,
                RefreshToken: null,
                RefreshTokenExpiresAt: null,
                MfaEnabled: createdUser.MfaEnabled,
                EmailVerified: false,
                EmailVerificationRequired: true,
                Message: msg,
                Username: createdUser.Username,
                ActivatedAt: createdUser.ActivatedAt,
                HostCreditBalance: createdUser.HostCreditBalance,
                EmailTwoFactorEnabled: createdUser.EmailTwoFactorEnabled,
            AccountId: createdUser.AccountCode));
        }

        var (rawRefresh, refreshHash, refreshExpiresAt) = _tokenService.IssueRefreshToken();
        _db.RefreshTokens.Add(new RefreshTokenEntity
        {
            Id = Guid.NewGuid(),
            UserId = createdUser.Id,
            TokenHash = refreshHash,
            CreatedAt = now,
            ExpiresAt = refreshExpiresAt,
            CreatedByIp = remoteIp
        });
        await _db.SaveChangesAsync(cancellationToken);

        var (token, expiresAt, _) = _tokenService.IssueUserToken(createdUser.Id, createdUser.Email, createdUser.Role, createdUser.SecurityStamp);
        return Created(string.Empty, new LoginResponseDto(
            createdUser.Id,
            createdUser.Email,
            createdUser.Role,
            token,
            expiresAt,
            rawRefresh,
            refreshExpiresAt,
            createdUser.MfaEnabled,
            EmailVerified: createdUser.EmailVerified,
            EmailVerificationRequired: false,
            Username: createdUser.Username,
            ActivatedAt: createdUser.ActivatedAt ?? createdUser.CreatedAt,
            HostCreditBalance: createdUser.HostCreditBalance,
            EmailTwoFactorEnabled: createdUser.EmailTwoFactorEnabled,
            AccountId: createdUser.AccountCode));
    }

    [HttpPost("mfa/enrol")]
    [Authorize(Policy = "UserAuthenticated")]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<MfaEnrolResponseDto>> EnrolMfa(CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var user = await _db.Users.Include(u => u.Mfa).FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null || user.IsDisabled)
            return Unauthorized();

        if (user.MfaEnabled && user.Mfa is { IsVerified: true })
        {
            return Conflict(new { error = "MFA is already enabled. Disable MFA with your password before re-enrolling." });
        }

        var secret = _totpService.GenerateBase32Secret();
        var protectedSecret = _totpService.ProtectSecret(secret);
        var now = DateTimeOffset.UtcNow;

        if (user.Mfa is null)
        {
            user.Mfa = new UserMfaEntity
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                ProtectedTotpSecret = protectedSecret,
                IsVerified = false,
                ConfiguredAt = now
            };
            _db.UserMfa.Add(user.Mfa);
        }
        else
        {
            user.Mfa.ProtectedTotpSecret = protectedSecret;
            user.Mfa.IsVerified = false;
            user.Mfa.ConfiguredAt = now;
            user.MfaEnabled = false;
        }

        await _db.SaveChangesAsync(cancellationToken);
        var uri = _totpService.BuildOtpAuthUri(GetOrganisationName(), user.Email, secret);
        return Ok(new MfaEnrolResponseDto(secret, uri));
    }

    [HttpPost("mfa/verify")]
    [Authorize(Policy = "UserAuthenticated")]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<MfaVerifyResponseDto>> VerifyMfa([FromBody] MfaVerifyRequestDto request, CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var user = await _db.Users.Include(u => u.Mfa).FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user?.Mfa is null)
            return BadRequest(new { error = "MFA enrolment has not been initiated." });

        var secret = _totpService.UnprotectSecret(user.Mfa.ProtectedTotpSecret);
        if (!_totpService.VerifyCode(secret, request.Code))
            return BadRequest(new { error = "Invalid TOTP verification code." });

        var now = DateTimeOffset.UtcNow;
        user.Mfa.IsVerified = true;
        user.MfaEnabled = true;

        var existingCodes = await _db.UserMfaRecoveryCodes.Where(c => c.UserId == user.Id).ToListAsync(cancellationToken);
        if (existingCodes.Count > 0)
            _db.UserMfaRecoveryCodes.RemoveRange(existingCodes);

        var rawCodes = _totpService.GenerateRecoveryCodes(8);
        foreach (var raw in rawCodes)
        {
            _db.UserMfaRecoveryCodes.Add(new UserMfaRecoveryCodeEntity
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                CodeHash = _totpService.HashRecoveryCode(raw),
                CreatedAt = now
            });
        }

        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "MfaEnabled",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = $"User {user.Email} verified and enabled TOTP MFA with 8 single-use recovery codes.",
            OccurredAt = now
        });
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(new MfaVerifyResponseDto(true, rawCodes));
    }

    [HttpPost("mfa/recovery-codes/regenerate")]
    [Authorize(Policy = "UserAuthenticated")]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<MfaVerifyResponseDto>> RegenerateRecoveryCodes(
        [FromBody] MfaRecoveryRegenerateRequestDto request,
        CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var user = await _db.Users.Include(u => u.Mfa).FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null || !user.MfaEnabled || user.Mfa is not { IsVerified: true })
            return BadRequest(new { error = "MFA must be enabled before regenerating recovery codes." });

        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var now = DateTimeOffset.UtcNow;

        if (!_passwordHasher.VerifyPassword(request.Password, user.PasswordHash))
        {
            await RecordFailedUserAttemptAsync(user, user.Email, remoteIp, "Invalid password during recovery code regeneration.", now, cancellationToken);
            return Unauthorized(new AuthErrorResponseDto("Incorrect password. Please try again.", "incorrect_password"));
        }

        var secret = _totpService.UnprotectSecret(user.Mfa.ProtectedTotpSecret);
        if (!_totpService.VerifyCode(secret, request.Code, now))
        {
            await RecordFailedUserAttemptAsync(user, user.Email, remoteIp, "Invalid TOTP code during recovery code regeneration.", now, cancellationToken);
            return Unauthorized(new { error = "Valid TOTP MFA code is required." });
        }
        var oldCodes = await _db.UserMfaRecoveryCodes.Where(c => c.UserId == user.Id).ToListAsync(cancellationToken);
        if (oldCodes.Count > 0)
            _db.UserMfaRecoveryCodes.RemoveRange(oldCodes);

        var newCodes = _totpService.GenerateRecoveryCodes(8);
        foreach (var raw in newCodes)
        {
            _db.UserMfaRecoveryCodes.Add(new UserMfaRecoveryCodeEntity
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                CodeHash = _totpService.HashRecoveryCode(raw),
                CreatedAt = now
            });
        }

        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "MfaRecoveryCodesRegenerated",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = $"User {user.Email} regenerated single-use MFA recovery codes.",
            OccurredAt = now
        });
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(new MfaVerifyResponseDto(true, newCodes));
    }

    [HttpPost("mfa/disable")]
    [Authorize(Policy = "UserAuthenticated")]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<IActionResult> DisableMfa([FromBody] MfaDisableRequestDto request, CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var user = await _db.Users.Include(u => u.Mfa).FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var now = DateTimeOffset.UtcNow;
        if (user is null || !_passwordHasher.VerifyPassword(request.Password, user.PasswordHash))
        {
            await RecordFailedUserAttemptAsync(user, user?.Email ?? "unknown", remoteIp, "Invalid password when disabling MFA.", now, cancellationToken);
            return Unauthorized(new AuthErrorResponseDto("Incorrect password. Please try again.", "incorrect_password"));
        }

        if (IsTwoFactorEnforcedOnLogin && user.MfaEnabled && user.Mfa is { IsVerified: true })
        {
            var mfaPassed = await VerifyUserMfaOrRecoveryCodeAsync(user, request.Code, request.RecoveryCode, now, cancellationToken);
            if (!mfaPassed)
            {
                await RecordFailedUserAttemptAsync(user, user.Email, remoteIp, "Invalid TOTP or recovery code when disabling MFA.", now, cancellationToken);
                return Unauthorized(new { error = "Valid TOTP MFA code or unused recovery code is required to disable MFA." });
            }
        }

        if (user.Mfa is not null)
        {
            _db.UserMfa.Remove(user.Mfa);
        }

        var existingCodes = await _db.UserMfaRecoveryCodes.Where(c => c.UserId == user.Id).ToListAsync(cancellationToken);
        if (existingCodes.Count > 0)
            _db.UserMfaRecoveryCodes.RemoveRange(existingCodes);

        user.MfaEnabled = false;
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "MfaDisabled",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = $"User {user.Email} disabled TOTP MFA.",
            OccurredAt = now
        });
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(new { mfaEnabled = false });
    }

    [HttpPost("reauthenticate")]
    [Authorize(Policy = "UserAuthenticated")]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<ReauthenticateResponseDto>> Reauthenticate(
        [FromBody] ReauthenticateRequestDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.Password))
            return BadRequest(new AuthErrorResponseDto("Please enter your password to continue.", "missing_password"));

        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var user = await _db.Users.Include(u => u.Mfa).FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null || user.IsDisabled)
            return Unauthorized(new AuthErrorResponseDto("Your session is no longer valid. Please sign in again.", "session_expired"));

        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var now = DateTimeOffset.UtcNow;

        if (!_passwordHasher.VerifyPassword(request.Password, user.PasswordHash))
        {
            await RecordFailedUserAttemptAsync(user, user.Email, remoteIp, "Invalid password during step-up reauthentication.", now, cancellationToken);
            return Unauthorized(new AuthErrorResponseDto("Incorrect password. Please try again.", "incorrect_password"));
        }

        if (IsTwoFactorEnforcedOnLogin && user.MfaEnabled && user.Mfa is { IsVerified: true })
        {
            var mfaPassed = await VerifyUserMfaOrRecoveryCodeAsync(user, request.MfaCode, request.RecoveryCode, now, cancellationToken);
            if (!mfaPassed)
            {
                await RecordFailedUserAttemptAsync(user, user.Email, remoteIp, "Missing or invalid MFA/recovery code during step-up reauthentication.", now, cancellationToken);
                return Unauthorized(new { error = "Valid 6-digit MFA code or unused recovery code is required.", code = "mfa_required", mfaRequired = true });
            }
        }

        var grant = await _stepUpGrantService.IssueAsync(user.Id, remoteIp, cancellationToken);
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "StepUpReauthSucceeded",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = $"Completed step-up reauthentication for {user.Email} from {remoteIp} (valid until {grant.ExpiresAt:O}).",
            OccurredAt = now
        });
        await _db.SaveChangesAsync(cancellationToken);

        return Ok(new ReauthenticateResponseDto(true, grant.ExpiresAt, grant.Token));
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<LoginResponseDto>> RefreshToken(
        [FromBody] RefreshTokenRequestDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
            return BadRequest(new AuthErrorResponseDto("Refresh token is required.", "missing_refresh_token"));

        var now = DateTimeOffset.UtcNow;
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var tokenHash = _tokenService.HashOpaqueToken(request.RefreshToken);

        var existing = await _db.RefreshTokens
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, cancellationToken);

        if (existing is null)
            return Unauthorized(new AuthErrorResponseDto("Your session has expired. Please sign in again.", "session_expired"));

        if (existing.RevokedAt is not null)
        {
            var activeTokens = await _db.RefreshTokens
                .Where(t => t.UserId == existing.UserId && t.RevokedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var t in activeTokens)
                t.RevokedAt = now;

            _db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "RefreshTokenReuseDetected",
                ActorUserId = existing.UserId,
                ActorEmail = existing.User.Email,
                Summary = $"Detected reuse of rotated refresh token for {existing.User.Email}; revoked all active refresh tokens.",
                OccurredAt = now
            });
            await _db.SaveChangesAsync(cancellationToken);
            return Unauthorized(new AuthErrorResponseDto("Your session has expired or been revoked. Please sign in again.", "session_expired"));
        }

        if (existing.ExpiresAt <= now || existing.User.IsDisabled || existing.User.IsDeleted)
            return Unauthorized(new AuthErrorResponseDto("Your session has expired. Please sign in again.", "session_expired"));

        if (IsEmailVerificationEnforced && !existing.User.EmailVerified)
            return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto(
                "Please verify your email address before signing in.",
                "email_not_verified",
                CanResendVerification: true,
                Email: existing.User.Email));

        var (newRawRefresh, newRefreshHash, newRefreshExpiresAt) = _tokenService.IssueRefreshToken();

        if (_db.Database.IsRelational())
        {
            await using var rotationTx = await _db.Database.BeginTransactionAsync(cancellationToken);
            var rotated = await _db.RefreshTokens
                .Where(t => t.Id == existing.Id && t.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(t => t.RevokedAt, now)
                    .SetProperty(t => t.ReplacedByTokenHash, newRefreshHash), cancellationToken);

            if (rotated == 0)
            {
                await rotationTx.RollbackAsync(cancellationToken);
                var activeTokens = await _db.RefreshTokens
                    .Where(t => t.UserId == existing.UserId && t.RevokedAt == null)
                    .ToListAsync(cancellationToken);
                foreach (var t in activeTokens)
                    t.RevokedAt = now;

                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "RefreshTokenReuseDetected",
                    ActorUserId = existing.UserId,
                    ActorEmail = existing.User.Email,
                    Summary = $"Detected concurrent or replayed refresh token use for {existing.User.Email}; revoked all active refresh tokens.",
                    OccurredAt = now
                });
                await _db.SaveChangesAsync(cancellationToken);
                return Unauthorized(new AuthErrorResponseDto("Your session has expired or been revoked. Please sign in again.", "session_expired"));
            }

            _db.RefreshTokens.Add(new RefreshTokenEntity
            {
                Id = Guid.NewGuid(),
                UserId = existing.UserId,
                TokenHash = newRefreshHash,
                CreatedAt = now,
                ExpiresAt = newRefreshExpiresAt,
                CreatedByIp = remoteIp
            });
            existing.User.LastKnownIp = remoteIp;
            await _db.SaveChangesAsync(cancellationToken);
            await rotationTx.CommitAsync(cancellationToken);
        }
        else
        {
            existing.RevokedAt = now;
            existing.ReplacedByTokenHash = newRefreshHash;
            existing.User.LastKnownIp = remoteIp;

            _db.RefreshTokens.Add(new RefreshTokenEntity
            {
                Id = Guid.NewGuid(),
                UserId = existing.UserId,
                TokenHash = newRefreshHash,
                CreatedAt = now,
                ExpiresAt = newRefreshExpiresAt,
                CreatedByIp = remoteIp
            });
            await _db.SaveChangesAsync(cancellationToken);
        }

        var (accessToken, expiresAt, _) = _tokenService.IssueUserToken(existing.User.Id, existing.User.Email, existing.User.Role, existing.User.SecurityStamp);
        var refreshUsername = string.IsNullOrWhiteSpace(existing.User.Username)
            ? (existing.User.Email.Contains('@') ? existing.User.Email[..existing.User.Email.IndexOf('@')] : existing.User.Email)
            : existing.User.Username;
        var refreshIsPrimary = await IsPrimaryAdministratorAsync(existing.User, cancellationToken);
        return Ok(new LoginResponseDto(
            existing.User.Id,
            existing.User.Email,
            existing.User.Role,
            accessToken,
            expiresAt,
            newRawRefresh,
            newRefreshExpiresAt,
            existing.User.MfaEnabled,
            EmailVerified: existing.User.EmailVerified,
            EmailVerificationRequired: false,
            Username: refreshUsername,
            ActivatedAt: existing.User.ActivatedAt ?? existing.User.CreatedAt,
            HostCreditBalance: existing.User.HostCreditBalance,
            EmailTwoFactorEnabled: existing.User.EmailTwoFactorEnabled,
            IsPrimaryAdministrator: refreshIsPrimary,
            AccountId: existing.User.AccountCode));
    }

    [HttpPost("logout")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<IActionResult> Logout(
        [FromBody] LogoutRequestDto? request,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var jti = User.FindFirst("jti")?.Value;
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var userId);

        if (!string.IsNullOrWhiteSpace(jti))
        {
            var exists = await _db.RevokedCredentials.AnyAsync(r => r.CredentialJti == jti, cancellationToken);
            if (!exists)
            {
                _db.RevokedCredentials.Add(new RevokedCredentialEntity
                {
                    Id = Guid.NewGuid(),
                    CredentialJti = jti,
                    UserId = userId == Guid.Empty ? null : userId,
                    Reason = "User signed out",
                    RevokedAt = now,
                    ExpiresAt = now.Add(_securityOptions.AccessTokenLifetime).AddMinutes(5)
                });
            }
        }

        if (!string.IsNullOrWhiteSpace(request?.RefreshToken))
        {
            var refreshHash = _tokenService.HashOpaqueToken(request.RefreshToken);
            var tokenEntity = await _db.RefreshTokens
                .FirstOrDefaultAsync(t => t.TokenHash == refreshHash && t.RevokedAt == null, cancellationToken);
            if (tokenEntity is not null)
                tokenEntity.RevokedAt = now;
        }

        if (userId != Guid.Empty)
        {
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
            if (user is not null)
                user.LastSeenAt = now;
        }

        await _db.SaveChangesAsync(cancellationToken);
        return Ok(new { status = "signed_out" });
    }

    [HttpGet("me")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<UserDto>> GetCurrentUser(CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null || user.IsDisabled)
            return Unauthorized();

        return Ok(new UserDto(
            user.Id,
            user.Email,
            user.Role,
            user.MfaEnabled,
            user.CreatedAt,
            user.IsDisabled,
            user.LockoutEnd,
            user.MaxHostQuota,
            user.EmailVerified,
            user.EmailVerifiedAt,
            string.IsNullOrWhiteSpace(user.Username) ? (user.Email.Contains('@') ? user.Email[..user.Email.IndexOf('@')] : user.Email) : user.Username,
            user.ActivatedAt ?? user.CreatedAt,
            user.HostCreditBalance,
            user.EmailTwoFactorEnabled,
            PermissionCeiling: LeoAccess.Contracts.Permissions.DevicePermissionGroups.Normalize((LeoAccess.Contracts.Permissions.DevicePermission)user.PermissionCeiling),
            PermissionSelection: LeoAccess.Contracts.Permissions.DevicePermissionGroups.Normalize((LeoAccess.Contracts.Permissions.DevicePermission)user.PermissionSelection),
            AccountCode: user.AccountCode,
            LastSeenAt: user.LastSeenAt));
    }

    [HttpPost("email-2fa/toggle")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<UserDto>> ToggleEmailTwoFactor(
        [FromBody] ToggleEmailTwoFactorRequestDto request,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.CurrentPassword))
            return BadRequest(new AuthErrorResponseDto("Your current password is required to change email two-factor authentication.", "invalid_request"));

        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null || user.IsDisabled)
            return Unauthorized();

        if (!_passwordHasher.VerifyPassword(request.CurrentPassword, user.PasswordHash))
            return Unauthorized(new AuthErrorResponseDto("Current password is incorrect.", "invalid_credentials"));

        var now = DateTimeOffset.UtcNow;
        user.EmailTwoFactorEnabled = request.Enabled;
        if (!request.Enabled)
        {
            var pending = await _db.EmailTwoFactorChallenges
                .Where(c => c.UserId == user.Id && c.ConsumedAt == null && c.InvalidatedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var c in pending)
                c.InvalidatedAt = now;
        }

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = request.Enabled ? "EmailTwoFactorEnabled" : "EmailTwoFactorDisabled",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = request.Enabled
                ? $"User {user.Email} enabled optional email-based two-factor authentication."
                : $"User {user.Email} disabled optional email-based two-factor authentication.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        return Ok(new UserDto(
            user.Id,
            user.Email,
            user.Role,
            user.MfaEnabled,
            user.CreatedAt,
            user.IsDisabled,
            user.LockoutEnd,
            user.MaxHostQuota,
            user.EmailVerified,
            user.EmailVerifiedAt,
            string.IsNullOrWhiteSpace(user.Username) ? (user.Email.Contains('@') ? user.Email[..user.Email.IndexOf('@')] : user.Email) : user.Username,
            user.ActivatedAt ?? user.CreatedAt,
            user.HostCreditBalance,
            user.EmailTwoFactorEnabled,
            PermissionCeiling: LeoAccess.Contracts.Permissions.DevicePermissionGroups.Normalize((LeoAccess.Contracts.Permissions.DevicePermission)user.PermissionCeiling),
            PermissionSelection: LeoAccess.Contracts.Permissions.DevicePermissionGroups.Normalize((LeoAccess.Contracts.Permissions.DevicePermission)user.PermissionSelection)));
    }

    [HttpPost("email-2fa/resend")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<AuthActionMessageDto>> ResendEmailTwoFactorCode(
        [FromBody] ResendEmailTwoFactorRequestDto request,
        CancellationToken cancellationToken)
    {
        const string genericMsg = "If an active sign-in verification challenge exists for this account, a new code has been sent.";
        if (request is null || request.ChallengeId == Guid.Empty || string.IsNullOrWhiteSpace(request.Email))
            return Ok(new AuthActionMessageDto(true, genericMsg, "email_2fa_resent"));

        var cleanEmail = request.Email.Trim().ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;

        var challenge = await _db.EmailTwoFactorChallenges
            .Include(c => c.User)
            .FirstOrDefaultAsync(c => c.Id == request.ChallengeId && c.User.Email == cleanEmail, cancellationToken);

        if (challenge is null || challenge.ConsumedAt is not null || challenge.InvalidatedAt is not null || challenge.ExpiresAt <= now)
            return Ok(new AuthActionMessageDto(true, genericMsg, "email_2fa_resent"));

        if (challenge.ResendCount >= 3)
            return StatusCode(StatusCodes.Status429TooManyRequests, new AuthErrorResponseDto("Maximum resend attempts reached for this verification code. Start sign-in again.", "email_2fa_resend_limit"));

        var cooldownSeconds = Math.Clamp(_securityOptions.EmailResendCooldownSeconds, 0, 3600);
        if (cooldownSeconds > 0 && (now - challenge.LastSentAt) < TimeSpan.FromSeconds(cooldownSeconds))
            return StatusCode(StatusCodes.Status429TooManyRequests, new AuthErrorResponseDto("Please wait a moment before requesting another verification code.", "email_2fa_resend_cooldown"));

        var freshCode = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        challenge.CodeHash = _tokenService.HashOpaqueToken(freshCode);
        challenge.ResendCount += 1;
        challenge.LastSentAt = now;
        challenge.ExpiresAt = now.AddMinutes(10);
        await _db.SaveChangesAsync(cancellationToken);

        var msg = AccountEmailComposer.BuildEmailTwoFactorCodeMessage(
            challenge.User.Email,
            challenge.User.DisplayName,
            freshCode,
            challenge.ExpiresAt,
            GetOrganisationName());
        await _emailSender.SendAsync(msg, cancellationToken);

        return Ok(new AuthActionMessageDto(true, genericMsg, "email_2fa_resent"));
    }

    [HttpPatch("profile")]
    [HttpPut("profile")]
    [HttpPost("profile")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<UserDto>> UpdateOwnProfile(
        [FromBody] UpdateProfileRequestDto? request,
        CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        if (request is null)
            return BadRequest(new AuthErrorResponseDto("Profile update payload is required.", "invalid_display_name"));

        if (!UsernamePolicy.TryValidate(request.NewUsername, out var cleanNewUsername, out var usernameError))
            return BadRequest(new AuthErrorResponseDto(usernameError, "invalid_username"));

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null || user.IsDisabled)
            return Unauthorized();

        var previousUsername = string.IsNullOrWhiteSpace(user.Username)
            ? (user.Email.Contains('@') ? user.Email[..user.Email.IndexOf('@')] : user.Email)
            : user.Username;
        if (string.Equals(cleanNewUsername, previousUsername, StringComparison.Ordinal))
            return Ok(ToUserDtoForAuth(user));

        var duplicate = await _db.Users
            .AsNoTracking()
            .AnyAsync(u => u.Id != user.Id && u.Username.ToLower() == cleanNewUsername, cancellationToken);
        if (duplicate)
            return Conflict(new AuthErrorResponseDto("That username is already in use.", "username_taken"));

        user.Username = cleanNewUsername;
        var now = DateTimeOffset.UtcNow;
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "UsernameChanged",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = $"User '{user.Email}' changed username from '{previousUsername}' to '{cleanNewUsername}'.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);

        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        await SendUsernameChangedNotificationAsync(
            user,
            previousUsername,
            cleanNewUsername,
            audit.Id,
            cancellationToken);

        return Ok(new UserDto(
            user.Id,
            user.Email,
            user.Role,
            user.MfaEnabled,
            user.CreatedAt,
            user.IsDisabled,
            user.LockoutEnd,
            user.MaxHostQuota,
            user.EmailVerified,
            user.EmailVerifiedAt,
            string.IsNullOrWhiteSpace(user.Username) ? (user.Email.Contains('@') ? user.Email[..user.Email.IndexOf('@')] : user.Email) : user.Username,
            user.ActivatedAt ?? user.CreatedAt,
            user.HostCreditBalance,
            user.EmailTwoFactorEnabled,
            PermissionCeiling: LeoAccess.Contracts.Permissions.DevicePermissionGroups.Normalize((LeoAccess.Contracts.Permissions.DevicePermission)user.PermissionCeiling),
            PermissionSelection: LeoAccess.Contracts.Permissions.DevicePermissionGroups.Normalize((LeoAccess.Contracts.Permissions.DevicePermission)user.PermissionSelection)));
    }

    [HttpPost("change-password")]
    [Authorize(Policy = "UserAuthenticated")]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<LoginResponseDto>> ChangeOwnPassword(
        [FromBody] ChangePasswordRequestDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.CurrentPassword))
            return BadRequest(new AuthErrorResponseDto("Current password is required.", "missing_password"));

        if (!PasswordPolicyValidator.TryValidate(request.NewPassword, out var policyError))
            return BadRequest(new AuthErrorResponseDto(policyError, "weak_password"));

        if (request.ConfirmPassword is not null && !string.Equals(request.NewPassword, request.ConfirmPassword, StringComparison.Ordinal))
            return BadRequest(new AuthErrorResponseDto("New passwords do not match.", "password_mismatch"));

        if (string.Equals(request.CurrentPassword, request.NewPassword, StringComparison.Ordinal))
            return BadRequest(new AuthErrorResponseDto("Your new password must be different from your current password.", "password_unchanged"));

        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var user = await _db.Users.Include(u => u.Mfa).FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null || user.IsDisabled)
            return Unauthorized();

        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var now = DateTimeOffset.UtcNow;

        if (!_passwordHasher.VerifyPassword(request.CurrentPassword, user.PasswordHash))
        {
            await RecordFailedUserAttemptAsync(user, user.Email, remoteIp, "Invalid current password during password change.", now, cancellationToken);
            return Unauthorized(new AuthErrorResponseDto("Current password is incorrect.", "incorrect_password"));
        }

        if (IsTwoFactorEnforcedOnLogin && user.MfaEnabled && user.Mfa is { IsVerified: true })
        {
            var mfaPassed = await VerifyUserMfaOrRecoveryCodeAsync(user, request.MfaCode, request.RecoveryCode, now, cancellationToken);
            if (!mfaPassed)
            {
                await RecordFailedUserAttemptAsync(user, user.Email, remoteIp, "Invalid MFA code during password change.", now, cancellationToken);
                return Unauthorized(new { error = "Valid 6-digit MFA code or unused recovery code is required.", code = "mfa_required", mfaRequired = true });
            }
        }

        user.PasswordHash = _passwordHasher.HashPassword(request.NewPassword);
        user.FailedLoginCount = 0;
        user.LockoutEnd = null;

        // The current Controller signs itself out after a successful change, while other
        // signed-in sessions remain valid. The security stamp is intentionally unchanged.
        var (newRawRefresh, newRefreshHash, newRefreshExpiresAt) = _tokenService.IssueRefreshToken();
        _db.RefreshTokens.Add(new RefreshTokenEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = newRefreshHash,
            CreatedAt = now,
            ExpiresAt = newRefreshExpiresAt,
            CreatedByIp = remoteIp
        });

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "PasswordChanged",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = $"User '{user.Email}' changed their password. Other signed-in sessions were left active.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        await SendPasswordChangedNotificationAsync(user, $"change:{audit.Id:N}", cancellationToken);

        var (accessToken, expiresAt, _) = _tokenService.IssueUserToken(user.Id, user.Email, user.Role, user.SecurityStamp);
        var changedPwUsername = string.IsNullOrWhiteSpace(user.Username)
            ? (user.Email.Contains('@') ? user.Email[..user.Email.IndexOf('@')] : user.Email)
            : user.Username;
        return Ok(new LoginResponseDto(
            user.Id,
            user.Email,
            user.Role,
            accessToken,
            expiresAt,
            newRawRefresh,
            newRefreshExpiresAt,
            user.MfaEnabled,
            EmailVerified: user.EmailVerified,
            EmailVerificationRequired: false,
            Message: "Password updated successfully. Sign in again with your new password.",
            Username: changedPwUsername,
            ActivatedAt: user.ActivatedAt ?? user.CreatedAt,
            HostCreditBalance: user.HostCreditBalance,
            EmailTwoFactorEnabled: user.EmailTwoFactorEnabled,
            AccountId: user.AccountCode));
    }

    [HttpPost("profile/email/request-change")]
    [Authorize(Policy = "UserAuthenticated")]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<AuthActionMessageDto>> RequestEmailChange(
        [FromBody] RequestEmailChangeRequestDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.CurrentPassword))
            return BadRequest(new AuthErrorResponseDto("Current password is required to change your email address.", "missing_password"));

        if (!PasswordPolicyValidator.IsValidEmailFormat(request.NewEmail))
            return BadRequest(new AuthErrorResponseDto("Please enter a valid new email address.", "invalid_email"));

        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null || user.IsDisabled)
            return Unauthorized();

        var cleanNewEmail = request.NewEmail.Trim().ToLowerInvariant();
        if (string.Equals(cleanNewEmail, user.Email, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new AuthErrorResponseDto("That is already your current email address.", "email_unchanged"));

        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var now = DateTimeOffset.UtcNow;

        if (!_passwordHasher.VerifyPassword(request.CurrentPassword, user.PasswordHash))
        {
            await RecordFailedUserAttemptAsync(user, user.Email, remoteIp, "Invalid password when requesting email change.", now, cancellationToken);
            return Unauthorized(new AuthErrorResponseDto("Current password is incorrect.", "incorrect_password"));
        }

        var cooldown = TimeSpan.FromSeconds(Math.Clamp(_securityOptions.EmailResendCooldownSeconds, 0, 3600));
        if (cooldown > TimeSpan.Zero && !TryAcquireCooldown(EmailChangeCooldownTracker, $"{user.Id}", now, cooldown))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new AuthErrorResponseDto(
                "Please wait a moment before requesting another email change confirmation.",
                "rate_limited"));
        }

        if (await _db.Users.AnyAsync(u => u.Email == cleanNewEmail && u.Id != user.Id, cancellationToken))
            return Conflict(new AuthErrorResponseDto("That email address is already associated with another account.", "email_exists"));

        var openTokens = await _db.EmailVerificationTokens
            .Where(t => t.UserId == user.Id && t.ConsumedAt == null && t.InvalidatedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var open in openTokens)
            open.InvalidatedAt = now;

        var expiresAt = now.AddMinutes(Math.Clamp(_securityOptions.EmailVerificationTokenLifetimeMinutes, 5, 60 * 72));
        var rawChangeToken = EmailChangeTokenHelper.IssueToken(_signingKey.Value, user.Id, cleanNewEmail, user.SecurityStamp, expiresAt);
        var tokenHash = _tokenService.HashOpaqueToken(rawChangeToken);

        _db.EmailVerificationTokens.Add(new EmailVerificationTokenEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = tokenHash,
            CreatedAt = now,
            ExpiresAt = expiresAt,
            RequestedFromIp = remoteIp
        });

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "EmailChangeRequested",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = $"User '{user.Email}' requested verified email address change to '{cleanNewEmail}' from {remoteIp}.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        var baseUrl = await AccountEmailComposer.ResolveTrustedPublicBaseUrlAsync(_db, _relayOptions, Request, _env.IsDevelopment(), cancellationToken);
        var sent = false;
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            var variables = EmailTemplateCatalog.BuildUserVariables(
                user.Username,
                user.Username,
                cleanNewEmail,
                user.Id,
                baseUrl,
                _emailTemplates.SupportEmail,
                DateTimeOffset.UtcNow,
                user.AccountCode);
            variables["confirm_link"] = $"{baseUrl.TrimEnd('/')}/verify-email-change?token={Uri.EscapeDataString(rawChangeToken)}";
            variables["expires_at"] = $"{expiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC";
            var tokenKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawChangeToken)))[..16];
            var sendResult = await _emailNotifications.SendAsync(
                new EmailNotificationEvent(
                    EmailTemplateKeys.EmailChangeVerification,
                    $"email-change:{user.Id:N}:{tokenKey}",
                    cleanNewEmail,
                    user.Id,
                    variables),
                cancellationToken);
            sent = sendResult.Sent;
        }

        var responseMessage = sent
            ? "Verification link sent."
            : $"The verification link could not be emailed to {cleanNewEmail} because email delivery is not configured on this server.";

        return Ok(new AuthActionMessageDto(true, responseMessage, "email_change_verification_sent"));
    }

    [HttpPost("profile/email/confirm-change")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    public async Task<ActionResult<VerifyEmailResponseDto>> ConfirmEmailChange(
        [FromBody] ConfirmEmailChangeRequestDto request,
        CancellationToken cancellationToken)
    {
        if (!EmailChangeTokenHelper.TryValidateToken(_signingKey.Value, request.Token, out var payload) || payload is null)
            return BadRequest(new VerifyEmailResponseDto(false, "invalid", "This email change confirmation link is invalid."));

        var tokenHash = _tokenService.HashOpaqueToken(request.Token.Trim());
        var record = await _db.EmailVerificationTokens
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash && t.UserId == payload.UserId, cancellationToken);

        if (record is null)
            return BadRequest(new VerifyEmailResponseDto(false, "invalid", "This email change confirmation link is invalid."));

        if (record.ConsumedAt is not null)
            return Conflict(new VerifyEmailResponseDto(false, "already_used", "This email change confirmation link has already been used.", record.User.Email));

        var now = DateTimeOffset.UtcNow;
        if (record.InvalidatedAt is not null || record.ExpiresAt <= now || DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAtUnixSeconds) <= now)
            return StatusCode(StatusCodes.Status410Gone, new VerifyEmailResponseDto(false, "expired", "This email change confirmation link has expired. Request a new change from your Profile page."));

        if (record.User.IsDisabled)
            return StatusCode(StatusCodes.Status403Forbidden, new VerifyEmailResponseDto(false, "disabled", "This account is disabled."));

        if (!string.Equals(record.User.SecurityStamp, payload.SecurityStamp, StringComparison.Ordinal))
            return StatusCode(StatusCodes.Status410Gone, new VerifyEmailResponseDto(false, "invalidated", "This link is no longer valid because your account security state changed. Request a new email change from Profile."));

        var normalizedNewEmail = payload.NewEmail.Trim().ToLowerInvariant();
        if (!PasswordPolicyValidator.IsValidEmailFormat(normalizedNewEmail))
            return BadRequest(new VerifyEmailResponseDto(false, "invalid", "Invalid target email address."));

        if (await _db.Users.AnyAsync(u => u.Email == normalizedNewEmail && u.Id != record.UserId, cancellationToken))
            return Conflict(new VerifyEmailResponseDto(false, "email_exists", "That email address is already in use by another account."));

        var previousEmail = record.User.Email;
        record.ConsumedAt = now;
        record.User.Email = normalizedNewEmail;
        record.User.EmailVerified = true;
        record.User.EmailVerifiedAt = now;
        record.User.SecurityStamp = Guid.NewGuid().ToString("N");

        // Synchronise the updated email address across owned Hosts, Controller workstations, and active invitations
        // so People & Accounts and every management screen automatically reflect the new address.
        var ownedDevices = await _db.Devices
            .Where(d => d.OwnerUserId == record.UserId)
            .ToListAsync(cancellationToken);
        foreach (var d in ownedDevices)
            d.OwnerEmail = normalizedNewEmail;

        var ownedControllers = await _db.ControllerDevices
            .Where(c => c.UserId == record.UserId)
            .ToListAsync(cancellationToken);
        foreach (var c in ownedControllers)
            c.UserEmail = normalizedNewEmail;

        var ownedTokens = await _db.EnrolmentTokens
            .Where(t => t.OwnerUserId == record.UserId || t.IssuedByUserId == record.UserId)
            .ToListAsync(cancellationToken);
        foreach (var t in ownedTokens)
        {
            if (t.OwnerUserId == record.UserId)
                t.OwnerEmail = normalizedNewEmail;
            if (t.IssuedByUserId == record.UserId)
                t.IssuedByEmail = normalizedNewEmail;
        }

        var ownedPackages = await _db.EnrolmentPackages
            .Where(p => p.OwnerUserId == record.UserId)
            .ToListAsync(cancellationToken);
        foreach (var p in ownedPackages)
            p.OwnerEmail = normalizedNewEmail;

        var activeRefreshTokens = await _db.RefreshTokens
            .Where(t => t.UserId == record.UserId && t.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var rt in activeRefreshTokens)
            rt.RevokedAt = now;

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "EmailAddressChanged",
            ActorUserId = record.UserId,
            ActorEmail = normalizedNewEmail,
            Summary = $"User changed verified email address from '{previousEmail}' to '{normalizedNewEmail}'; revoked {activeRefreshTokens.Count} active refresh token(s).",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        return Ok(new VerifyEmailResponseDto(
            true,
            "email_changed",
            $"Your email address has been updated to {normalizedNewEmail}. Please sign in with your new email address.",
            normalizedNewEmail));
    }

    [HttpGet("events")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<IReadOnlyList<AuthenticationEventDto>>> GetAuthEvents(CancellationToken cancellationToken)
    {
        var events = await _db.AuthenticationEvents
            .OrderByDescending(e => e.OccurredAt)
            .Take(200)
            .Select(e => new AuthenticationEventDto(e.Id, e.SubjectType, e.SubjectIdentifier, e.Succeeded, e.FailureReason, e.RemoteIp, e.OccurredAt))
            .ToListAsync(cancellationToken);
        return Ok(events);
    }

    private static UserDto ToUserDtoForAuth(UserEntity user) =>
        new(
            user.Id,
            user.Email,
            user.Role,
            user.MfaEnabled,
            user.CreatedAt,
            user.IsDisabled,
            user.LockoutEnd,
            user.MaxHostQuota,
            user.EmailVerified,
            user.EmailVerifiedAt,
            string.IsNullOrWhiteSpace(user.Username)
                ? (user.Email.Contains('@') ? user.Email[..user.Email.IndexOf('@')] : user.Email)
                : user.Username,
            user.ActivatedAt ?? user.CreatedAt,
            user.HostCreditBalance,
            user.EmailTwoFactorEnabled,
            user.IsDeleted,
            user.DeletedAt);

    private async Task<bool> TrySendVerificationEmailAsync(
        UserEntity user,
        string rawVerifyToken,
        DateTimeOffset expiresAtUtc,
        CancellationToken ct)
    {
        var baseUrl = await AccountEmailComposer.ResolveTrustedPublicBaseUrlAsync(_db, _relayOptions, Request, _env.IsDevelopment(), ct);
        if (string.IsNullOrWhiteSpace(baseUrl))
            return false;

        var variables = EmailTemplateCatalog.BuildUserVariables(
            user.Username,
            user.Username,
            user.Email,
            user.Id,
            baseUrl,
            _emailTemplates.SupportEmail,
            DateTimeOffset.UtcNow,
            user.AccountCode);
        variables["verify_link"] = $"{baseUrl.TrimEnd('/')}/verify-email?token={Uri.EscapeDataString(rawVerifyToken)}";
        variables["expires_at"] = $"{expiresAtUtc.UtcDateTime:yyyy-MM-dd HH:mm} UTC";

        var tokenKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawVerifyToken)))[..16];
        var result = await _emailNotifications.SendAsync(
            new EmailNotificationEvent(
                EmailTemplateKeys.EmailVerification,
                $"email-verification:{user.Id:N}:{tokenKey}",
                user.Email,
                user.Id,
                variables),
            ct);
        return result.Sent;
    }

    private static bool TryAcquireCooldown(
        ConcurrentDictionary<string, DateTimeOffset> tracker,
        string key,
        DateTimeOffset now,
        TimeSpan cooldown)
    {
        if (tracker.TryGetValue(key, out var last) && now - last < cooldown)
            return false;
        tracker[key] = now;
        return true;
    }

    private async Task<(bool Handled, ActionResult<LoginResponseDto>? Response)> TryEvaluateEmergencyPasscodeLoginAsync(
        LoginRequestDto request,
        UserEntity? existingUser,
        string cleanEmail,
        string remoteIp,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var envPasscode = Environment.GetEnvironmentVariable("ADMIN_PASSCODE")?.Trim();
        if (string.IsNullOrWhiteSpace(envPasscode) || envPasscode.Length < MinEmergencyPasscodeLength)
            return (false, null);

        var suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(request.Password));
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(envPasscode));
        if (!CryptographicOperations.FixedTimeEquals(suppliedHash, expectedHash))
            return (false, null);

        var expiresAtStr = Environment.GetEnvironmentVariable("ADMIN_PASSCODE_EXPIRES_AT")?.Trim();
        if (!string.IsNullOrWhiteSpace(expiresAtStr)
            && (!DateTimeOffset.TryParse(expiresAtStr, out var passcodeExpiry) || passcodeExpiry <= now))
        {
            _db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "EmergencyPasscodeRejected",
                ActorEmail = cleanEmail,
                Summary = $"Rejected expired ADMIN_PASSCODE login attempt from {remoteIp}.",
                OccurredAt = now
            });
            await _db.SaveChangesAsync(cancellationToken);
            return (true, Unauthorized(new AuthErrorResponseDto("Emergency administrator passcode has expired.", "emergency_passcode_expired")));
        }

        if (!string.IsNullOrWhiteSpace(request.ExpectedRole) && !AppRoles.IsAdministrator(request.ExpectedRole))
        {
            return (true, StatusCode(StatusCodes.Status403Forbidden, new AuthErrorResponseDto(
                "Emergency administrator recovery must be performed through the Administrator portal.",
                "wrong_portal_role")));
        }

        var pinnedEmergencyEmail = Environment.GetEnvironmentVariable("ADMIN_EMERGENCY_EMAIL")?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(pinnedEmergencyEmail) && !string.Equals(cleanEmail, pinnedEmergencyEmail, StringComparison.Ordinal))
        {
            await RecordFailedUserAttemptAsync(existingUser, cleanEmail, remoteIp, "Email not authorised for emergency passcode recovery.", now, cancellationToken);
            return (true, Unauthorized(new AuthErrorResponseDto("We couldn't sign you in with those details.", "invalid_credentials")));
        }

        var anyAdminExists = await _db.SystemBootstraps.AnyAsync(b => b.Key == "PRIMARY_ADMIN", cancellationToken)
            || await _db.Users.AnyAsync(u => u.Role == AppRoles.Administrator, cancellationToken);

        if (anyAdminExists)
        {
            var emergencyExplicitlyEnabled = string.Equals(
                Environment.GetEnvironmentVariable("ADMIN_EMERGENCY_LOGIN_ENABLED")?.Trim(),
                "true",
                StringComparison.OrdinalIgnoreCase);

            if (!emergencyExplicitlyEnabled)
            {
                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "EmergencyPasscodeBlocked",
                    ActorEmail = cleanEmail,
                    Summary = $"Blocked ADMIN_PASSCODE login for {cleanEmail} from {remoteIp} because primary administrator is already provisioned and ADMIN_EMERGENCY_LOGIN_ENABLED is not true.",
                    OccurredAt = now
                });
                await _db.SaveChangesAsync(cancellationToken);
                return (true, Unauthorized(new AuthErrorResponseDto("Emergency passcode login is disabled after initial administrator setup.", "emergency_passcode_disabled")));
            }

            if (existingUser is null || !AppRoles.IsAdministrator(existingUser.Role) || existingUser.IsDisabled)
            {
                await RecordFailedUserAttemptAsync(existingUser, cleanEmail, remoteIp, "Emergency passcode rejected: target account is not the active Administrator.", now, cancellationToken);
                return (true, Unauthorized(new AuthErrorResponseDto("We couldn't sign you in with those details.", "invalid_credentials")));
            }

            if (IsTwoFactorEnforcedOnLogin && existingUser.MfaEnabled && existingUser.Mfa is { IsVerified: true })
            {
                var mfaPassed = await VerifyUserMfaOrRecoveryCodeAsync(existingUser, request.MfaCode, request.RecoveryCode, now, cancellationToken);
                if (!mfaPassed)
                {
                    await RecordFailedUserAttemptAsync(existingUser, cleanEmail, remoteIp, "Emergency passcode rejected: missing or invalid MFA/recovery code.", now, cancellationToken);
                    return (true, Unauthorized(new { error = "Valid 6-digit MFA code or unused recovery code is required.", code = "mfa_required", mfaRequired = true }));
                }
            }

            var response = await IssueSuccessfulLoginResponseAsync(existingUser, remoteIp, now, isEmergencyPasscode: true, cancellationToken);
            return (true, response);
        }

        // Initial bootstrap when NO Administrator exists yet: atomically claim PRIMARY_ADMIN.
        await SetupLock.WaitAsync(cancellationToken);
        try
        {
            var claimedConcurrently = await _db.SystemBootstraps.AnyAsync(b => b.Key == "PRIMARY_ADMIN", cancellationToken)
                || await _db.Users.AnyAsync(u => u.Role == AppRoles.Administrator, cancellationToken);
            if (claimedConcurrently)
            {
                return (true, Conflict(new AuthErrorResponseDto("Administrator account was already initialized.", "admin_already_configured")));
            }

            if (existingUser is not null)
            {
                return (true, Conflict(new AuthErrorResponseDto("An existing non-Administrator account cannot be elevated via emergency bootstrap.", "admin_escalation_denied")));
            }

            var newAdmin = new UserEntity
            {
                Id = Guid.NewGuid(),
                AccountCode = AccountCodePolicy.PrimaryAdministratorCode,
                Email = cleanEmail,
                Username = cleanEmail.Contains('@') ? cleanEmail[..cleanEmail.IndexOf('@')] : cleanEmail,
                PasswordHash = _passwordHasher.HashPassword(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
                Role = AppRoles.Administrator,
                MfaEnabled = false,
                EmailVerified = false,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                CreatedAt = now,
                LastKnownIp = remoteIp
            };

            _db.SystemBootstraps.Add(new SystemBootstrapEntity
            {
                Key = "PRIMARY_ADMIN",
                ClaimedByUserId = newAdmin.Id,
                ClaimedByEmail = newAdmin.Email,
                ClaimedAt = now
            });
            _db.Users.Add(newAdmin);
            _db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "AdminClaimedViaEmergencyPasscode",
                ActorUserId = newAdmin.Id,
                ActorEmail = newAdmin.Email,
                Summary = $"Provisioned initial administrator {newAdmin.Email} via ADMIN_PASSCODE bootstrap from {remoteIp}.",
                OccurredAt = now
            });
            await _db.SaveChangesAsync(cancellationToken);

            var response = await IssueSuccessfulLoginResponseAsync(newAdmin, remoteIp, now, isEmergencyPasscode: true, cancellationToken);
            return (true, response);
        }
        finally
        {
            SetupLock.Release();
        }
    }

    private async Task<bool> VerifyUserMfaOrRecoveryCodeAsync(
        UserEntity user,
        string? mfaCode,
        string? recoveryCode,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (user.Mfa is { IsVerified: true } && !string.IsNullOrWhiteSpace(mfaCode))
        {
            var secret = _totpService.UnprotectSecret(user.Mfa.ProtectedTotpSecret);
            if (_totpService.VerifyCode(secret, mfaCode, now))
                return true;
        }

        if (!string.IsNullOrWhiteSpace(recoveryCode))
        {
            var unusedCodes = await _db.UserMfaRecoveryCodes
                .Where(c => c.UserId == user.Id && c.UsedAt == null)
                .ToListAsync(ct);

            var matched = unusedCodes.FirstOrDefault(c => _totpService.VerifyRecoveryCodeHash(recoveryCode, c.CodeHash));
            if (matched is null)
                return false;

            bool consumed;
            if (_db.Database.IsRelational())
            {
                var updated = await _db.UserMfaRecoveryCodes
                    .Where(c => c.Id == matched.Id && c.UsedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now), ct);
                consumed = updated == 1;
            }
            else
            {
                matched.UsedAt = now;
                consumed = true;
            }

            if (consumed)
            {
                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "MfaRecoveryCodeUsed",
                    ActorUserId = user.Id,
                    ActorEmail = user.Email,
                    Summary = $"Single-use MFA recovery code consumed by {user.Email}.",
                    OccurredAt = now
                });
                return true;
            }
        }

        return false;
    }

    private async Task<ActionResult<LoginResponseDto>> IssueSuccessfulLoginResponseAsync(
        UserEntity user,
        string remoteIp,
        DateTimeOffset now,
        bool isEmergencyPasscode,
        CancellationToken cancellationToken)
    {
        user.FailedLoginCount = 0;
        user.LockoutEnd = null;
        user.LastKnownIp = remoteIp;
        user.LastSeenAt = now;
        if (string.IsNullOrWhiteSpace(user.SecurityStamp))
            user.SecurityStamp = Guid.NewGuid().ToString("N");

        var (rawRefresh, refreshHash, refreshExpiresAt) = _tokenService.IssueRefreshToken();
        _db.RefreshTokens.Add(new RefreshTokenEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = refreshHash,
            CreatedAt = now,
            ExpiresAt = refreshExpiresAt,
            CreatedByIp = remoteIp
        });
        var authEvent = new AuthenticationEventEntity
        {
            Id = Guid.NewGuid(),
            SubjectType = "User",
            SubjectIdentifier = user.Email,
            Succeeded = true,
            FailureReason = string.Empty,
            RemoteIp = remoteIp,
            OccurredAt = now
        };
        _db.AuthenticationEvents.Add(authEvent);
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = isEmergencyPasscode ? "EmergencyAdminPasscodeUsed" : "AuthSuccess",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = isEmergencyPasscode
                ? $"Emergency ADMIN_PASSCODE sign-in succeeded for {user.Email} from {remoteIp}."
                : $"User signed in ({user.Role}, EmailVerified={user.EmailVerified}).",
            OccurredAt = now
        });
        await _db.SaveChangesAsync(cancellationToken);
        await _userNotifications.CreateAsync(
            user.Id,
            NotificationEventTypes.Login,
            "Successful sign-in",
            $"Your LEO ACCESS account was signed in at {now:yyyy-MM-dd HH:mm} UTC.",
            $"login:{authEvent.Id:N}",
            "profile",
            cancellationToken);

        var (token, expiresAt, _) = _tokenService.IssueUserToken(user.Id, user.Email, user.Role, user.SecurityStamp);
        var loginUsername = string.IsNullOrWhiteSpace(user.Username)
            ? (user.Email.Contains('@') ? user.Email[..user.Email.IndexOf('@')] : user.Email)
            : user.Username;
        var isPrimaryAdministrator = await IsPrimaryAdministratorAsync(user, cancellationToken);
        return Ok(new LoginResponseDto(
            user.Id,
            user.Email,
            user.Role,
            token,
            expiresAt,
            rawRefresh,
            refreshExpiresAt,
            user.MfaEnabled,
            EmailVerified: user.EmailVerified,
            EmailVerificationRequired: false,
            Username: loginUsername,
            ActivatedAt: user.ActivatedAt ?? user.CreatedAt,
            HostCreditBalance: user.HostCreditBalance,
            EmailTwoFactorEnabled: user.EmailTwoFactorEnabled,
            IsPrimaryAdministrator: isPrimaryAdministrator,
            AccountId: user.AccountCode));
    }

    private async Task<(bool Passed, ActionResult<LoginResponseDto>? FailureResponse)> EvaluateEmailTwoFactorOnLoginAsync(
        UserEntity user,
        LoginRequestDto request,
        string remoteIp,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.EmailTwoFactorCode))
        {
            var priorChallenges = await _db.EmailTwoFactorChallenges
                .Where(c => c.UserId == user.Id && c.ConsumedAt == null && c.InvalidatedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var c in priorChallenges)
                c.InvalidatedAt = now;

            var rawCode = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            var challenge = new EmailTwoFactorChallengeEntity
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                CodeHash = _tokenService.HashOpaqueToken(rawCode),
                CreatedAt = now,
                LastSentAt = now,
                ExpiresAt = now.AddMinutes(10),
                AttemptCount = 0,
                MaxAttempts = 5,
                ResendCount = 0,
                RequestedFromIp = remoteIp
            };
            _db.EmailTwoFactorChallenges.Add(challenge);
            _db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "EmailTwoFactorCodeSent",
                ActorUserId = user.Id,
                ActorEmail = user.Email,
                Summary = $"Issued 6-digit email verification code challenge {challenge.Id} for {user.Email} from {remoteIp}.",
                OccurredAt = now
            });
            await _db.SaveChangesAsync(cancellationToken);

            var msg = AccountEmailComposer.BuildEmailTwoFactorCodeMessage(
                user.Email,
                user.DisplayName,
                rawCode,
                challenge.ExpiresAt,
                GetOrganisationName());
            await _emailSender.SendAsync(msg, cancellationToken);

            return (false, Unauthorized(new
            {
                error = "A 6-digit verification code has been sent to your email address. Enter it to complete sign-in.",
                code = "email_2fa_required",
                emailTwoFactorRequired = true,
                emailTwoFactorChallengeId = challenge.Id
            }));
        }

        EmailTwoFactorChallengeEntity? activeChallenge = null;
        if (request.EmailTwoFactorChallengeId is Guid cid && cid != Guid.Empty)
        {
            activeChallenge = await _db.EmailTwoFactorChallenges
                .FirstOrDefaultAsync(c => c.Id == cid && c.UserId == user.Id, cancellationToken);
        }
        else
        {
            activeChallenge = await _db.EmailTwoFactorChallenges
                .Where(c => c.UserId == user.Id && c.ConsumedAt == null && c.InvalidatedAt == null)
                .OrderByDescending(c => c.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
        }

        if (activeChallenge is null || activeChallenge.ConsumedAt is not null || activeChallenge.InvalidatedAt is not null)
        {
            return (false, Unauthorized(new
            {
                error = "Your email verification code is invalid or no longer active. Sign in again to request a fresh code.",
                code = "email_2fa_invalid",
                emailTwoFactorRequired = true
            }));
        }

        if (activeChallenge.ExpiresAt <= now)
        {
            activeChallenge.InvalidatedAt = now;
            await _db.SaveChangesAsync(cancellationToken);
            return (false, Unauthorized(new
            {
                error = "Your email verification code has expired. Sign in again to request a new code.",
                code = "email_2fa_expired",
                emailTwoFactorRequired = true
            }));
        }

        if (activeChallenge.AttemptCount >= activeChallenge.MaxAttempts)
        {
            activeChallenge.InvalidatedAt = now;
            await _db.SaveChangesAsync(cancellationToken);
            return (false, StatusCode(StatusCodes.Status429TooManyRequests, new AuthErrorResponseDto(
                "Too many incorrect email verification attempts. Start sign-in again to request a new code.",
                "email_2fa_attempts_exceeded")));
        }

        var suppliedHash = _tokenService.HashOpaqueToken(request.EmailTwoFactorCode.Trim());
        var expectedBytes = Encoding.UTF8.GetBytes(activeChallenge.CodeHash);
        var suppliedBytes = Encoding.UTF8.GetBytes(suppliedHash);
        if (expectedBytes.Length != suppliedBytes.Length || !CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes))
        {
            activeChallenge.AttemptCount += 1;
            var exhausted = activeChallenge.AttemptCount >= activeChallenge.MaxAttempts;
            if (exhausted)
                activeChallenge.InvalidatedAt = now;
            await RecordFailedUserAttemptAsync(user, user.Email, remoteIp, "Invalid email 2FA verification code.", now, cancellationToken);
            if (exhausted)
            {
                return (false, StatusCode(StatusCodes.Status429TooManyRequests, new AuthErrorResponseDto(
                    "Too many incorrect email verification attempts. Start sign-in again to request a new code.",
                    "email_2fa_attempts_exceeded")));
            }
            return (false, Unauthorized(new
            {
                error = "Incorrect verification code. Please check your email and try again.",
                code = "email_2fa_invalid",
                emailTwoFactorRequired = true,
                emailTwoFactorChallengeId = activeChallenge.Id
            }));
        }

        activeChallenge.ConsumedAt = now;
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "EmailTwoFactorVerified",
            ActorUserId = user.Id,
            ActorEmail = user.Email,
            Summary = $"Verified email two-factor challenge {activeChallenge.Id} for {user.Email} from {remoteIp}.",
            OccurredAt = now
        });
        await _db.SaveChangesAsync(cancellationToken);
        return (true, null);
    }

    private async Task RecordFailedUserAttemptAsync(
        UserEntity? user,
        string cleanEmail,
        string remoteIp,
        string reason,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (user is not null && !user.IsDisabled)
        {
            user.FailedLoginCount += 1;
            if (user.FailedLoginCount >= MaxFailedLoginAttempts)
            {
                user.LockoutEnd = now.Add(LockoutDuration);
                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "AccountLockedOut",
                    ActorUserId = user.Id,
                    ActorEmail = cleanEmail,
                    Summary = $"Locked account {cleanEmail} for {LockoutDuration.TotalMinutes:F0} minutes after {user.FailedLoginCount} failed sign-in attempts from {remoteIp}.",
                    OccurredAt = now
                });
            }
        }

        _db.AuthenticationEvents.Add(new AuthenticationEventEntity
        {
            Id = Guid.NewGuid(),
            SubjectType = "User",
            SubjectIdentifier = cleanEmail,
            Succeeded = false,
            FailureReason = reason,
            RemoteIp = remoteIp,
            OccurredAt = now
        });
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "AuthFailure",
            ActorUserId = user?.Id,
            ActorEmail = cleanEmail,
            Summary = $"Failed sign-in attempt rejected from {remoteIp}: {reason}",
            OccurredAt = now
        });
        await _db.SaveChangesAsync(ct);
    }
}
