using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Reflection;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Common;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Contracts.Credits;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Diagnostics;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Network;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Media;
using LeoAccess.Media.Audio;
using LeoAccess.Media.WebRtc;
using LeoAccess.Security;

namespace LeoAccess.Controller.Services;

public sealed partial class SessionClient
{
    public Task<IReadOnlyList<EnrolmentTokenDto>> ListPendingEnrolmentTokensAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<EnrolmentTokenDto>>(
            HttpMethod.Get,
            "/api/devices/enrolment-tokens",
            payload: null,
            ct);

    public async Task RevokeEnrolmentTokenAsync(Guid tokenId, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"{_backendBaseUrl}/api/devices/enrolment-token/{tokenId}/revoke"),
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"Revoking enrolment token failed ({(int)res.StatusCode}): {err}");
        }
    }

    public Task<IReadOnlyList<EnrolmentPackageDto>> ListEnrolmentPackagesAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<EnrolmentPackageDto>>(HttpMethod.Get, "/api/devices/enrolment-packages", payload: null, ct);

    public async Task RevokeEnrolmentPackageAsync(Guid packageId, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"{_backendBaseUrl}/api/devices/enrolment-packages/{packageId}/revoke"),
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"Revoking enrolment package failed ({(int)res.StatusCode}): {err}");
        }
    }

    public Task<DeviceDto> ApproveDeviceAsync(Guid deviceId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DeviceDto>(HttpMethod.Post, $"/api/devices/{deviceId}/approve", payload: null, ct);

    public Task<DeviceDto> RejectDeviceAsync(Guid deviceId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DeviceDto>(HttpMethod.Post, $"/api/devices/{deviceId}/reject", payload: null, ct);

    public Task<IReadOnlyList<DeviceDto>> GetPendingInvitationRequestsAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<DeviceDto>>(HttpMethod.Get, "/api/devices/pending-invitation-requests", payload: null, ct);

    public Task<IReadOnlyList<HostInvitationRequestDto>> GetDeviceInvitationHistoryAsync(Guid deviceId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<HostInvitationRequestDto>>(HttpMethod.Get, $"/api/devices/{deviceId}/invitation-history", payload: null, ct);

    public Task<DeviceDto> ApproveRepeatInvitationAsync(Guid deviceId, Guid requestId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DeviceDto>(HttpMethod.Post, $"/api/devices/{deviceId}/invitation-requests/{requestId}/approve", payload: null, ct);

    public Task<HostInvitationRequestDto> RejectRepeatInvitationAsync(Guid deviceId, Guid requestId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<HostInvitationRequestDto>(HttpMethod.Post, $"/api/devices/{deviceId}/invitation-requests/{requestId}/reject", payload: null, ct);

    public Task<DeviceDto> RevokeDeviceAsync(Guid deviceId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DeviceDto>(HttpMethod.Post, $"/api/devices/{deviceId}/revoke", payload: null, ct);

    public Task<DeviceDto> DisconnectDeviceAsync(Guid deviceId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DeviceDto>(HttpMethod.Post, $"/api/devices/{deviceId:D}/disconnect", payload: null, ct);

    public async Task DeleteDeviceAsync(Guid deviceId, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            HttpMethod.Delete,
            $"{_backendBaseUrl}/api/devices/{deviceId:D}",
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            var structured = TryExtractErrorMessage(body);
            throw new InvalidOperationException(
                $"DELETE /api/devices/{deviceId:D} failed ({(int)res.StatusCode}): {(string.IsNullOrWhiteSpace(structured) ? body : structured)}");
        }
    }

    public Task<DeviceDto> RenameDeviceAsync(Guid deviceId, string displayName, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DeviceDto>(HttpMethod.Patch, $"/api/devices/{deviceId}/rename", new RenameDeviceRequestDto(displayName), ct);

    public Task<DeviceDto> ToggleDeviceUnattendedAsync(Guid deviceId, bool enabled, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DeviceDto>(HttpMethod.Patch, $"/api/devices/{deviceId}/unattended", new ToggleUnattendedDto(enabled), ct);

    public Task<EnrolmentTokenDto> IssueReEnrolTokenAsync(Guid deviceId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<EnrolmentTokenDto>(HttpMethod.Post, $"/api/devices/{deviceId}/re-enrol-token", payload: null, ct);

    public Task<DeviceDto> SuspendDeviceAsync(Guid deviceId, string? reason = null, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DeviceDto>(HttpMethod.Post, $"/api/devices/{deviceId}/suspend", new { reason }, ct);

    public Task<DeviceDto> UnsuspendDeviceAsync(Guid deviceId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DeviceDto>(HttpMethod.Post, $"/api/devices/{deviceId}/unsuspend", payload: null, ct);

    public Task<IReadOnlyList<SessionDto>> GetSessionsAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<SessionDto>>(HttpMethod.Get, "/api/sessions", payload: null, ct);

    public Task<IReadOnlyList<UserDto>> GetUsersAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<UserDto>>(HttpMethod.Get, "/api/users", payload: null, ct);

    public Task<IReadOnlyList<AdminFundingAuditDto>> GetAdminFundingAuditAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<AdminFundingAuditDto>>(
            HttpMethod.Get,
            "/api/users/funding-history",
            payload: null,
            ct);

    public Task<HostCreditTransactionDto> ReverseFundingAsync(Guid transactionId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<HostCreditTransactionDto>(
            HttpMethod.Post,
            $"/api/users/funding-history/{transactionId}/reverse",
            payload: null,
            ct);

    public Task<UserDto> CreateUserAsync(CreateUserRequestDto request, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<UserDto>(HttpMethod.Post, "/api/users", request, ct);

    public Task<UserDto> UpdateUserRoleAsync(Guid userId, string role, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<UserDto>(HttpMethod.Patch, $"/api/users/{userId}/role", new UpdateUserRoleDto(role), ct);

    public Task<UserDto> UpdateUserPermissionCeilingAsync(
        Guid userId,
        DevicePermission ceiling,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<UserDto>(
            HttpMethod.Put,
            $"/api/users/{userId}/permission-ceiling",
            new LeoAccess.Contracts.Permissions.UpdateUserPermissionCeilingDto(ceiling),
            ct);

    public Task<UserDto> UpdateUserPermissionSelectionAsync(
        Guid userId,
        DevicePermission selection,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<UserDto>(
            HttpMethod.Put,
            $"/api/users/{userId}/permission-selection",
            new LeoAccess.Contracts.Permissions.UpdateUserPermissionSelectionDto(selection),
            ct);

    public Task<TransferAdministratorResponseDto> TransferAdministratorAsync(Guid userId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<TransferAdministratorResponseDto>(
            HttpMethod.Post,
            $"/api/users/{userId}/transfer-administrator",
            payload: null,
            ct);

    public Task<IReadOnlyList<EmailTemplateSummaryDto>> GetEmailTemplatesAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<EmailTemplateSummaryDto>>(
            HttpMethod.Get,
            "/api/email-notifications/templates",
            payload: null,
            ct);

    public Task<EmailTemplateDto> GetEmailTemplateAsync(string key, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<EmailTemplateDto>(
            HttpMethod.Get,
            $"/api/email-notifications/templates/{Uri.EscapeDataString(key)}",
            payload: null,
            ct);

    public Task<EmailTemplateDto> UpdateEmailTemplateAsync(
        string key,
        UpdateEmailTemplateRequestDto request,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<EmailTemplateDto>(
            HttpMethod.Put,
            $"/api/email-notifications/templates/{Uri.EscapeDataString(key)}",
            request,
            ct);

    public async Task<string> UploadEmailTemplateAssetAsync(
        string key,
        string fileName,
        string contentType,
        byte[] bytes,
        CancellationToken ct = default)
    {
        EnsureAuthenticated();

        using var res = await SendAuthorizedAsync(
            () =>
            {
                var form = new MultipartFormDataContent();
                var file = new ByteArrayContent(bytes);
                file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
                form.Add(file, "file", System.IO.Path.GetFileName(fileName));
                return new HttpRequestMessage(
                    HttpMethod.Post,
                    $"{_backendBaseUrl}/api/email-notifications/templates/{Uri.EscapeDataString(key)}/assets")
                {
                    Content = form
                };
            },
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Email image upload failed");
        }

        var result = await res.Content.ReadFromJsonAsync<EmailAssetUploadResponseDto>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Empty email image upload response.");
        return result.Url;
    }

    public Task<RenderedEmailPreviewDto> PreviewEmailTemplateAsync(
        string key,
        PreviewEmailTemplateRequestDto request,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<RenderedEmailPreviewDto>(
            HttpMethod.Post,
            $"/api/email-notifications/templates/{Uri.EscapeDataString(key)}/preview",
            request,
            ct);

    public Task<SendTemplateTestEmailResponseDto> SendTemplateTestEmailAsync(
        string key,
        SendTemplateTestEmailRequestDto request,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<SendTemplateTestEmailResponseDto>(
            HttpMethod.Post,
            $"/api/email-notifications/templates/{Uri.EscapeDataString(key)}/test",
            request,
            ct);

    public Task<EmailTemplateDto> RestoreDefaultEmailTemplateAsync(string key, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<EmailTemplateDto>(
            HttpMethod.Post,
            $"/api/email-notifications/templates/{Uri.EscapeDataString(key)}/restore-default",
            payload: null,
            ct);

    public Task<IReadOnlyList<EmailDeliveryLogDto>> ListEmailDeliveriesAsync(
        string? templateKey = null,
        int take = 50,
        CancellationToken ct = default)
    {
        var path = $"/api/email-notifications/deliveries?take={Math.Clamp(take, 1, 200)}";
        if (!string.IsNullOrWhiteSpace(templateKey))
            path += $"&templateKey={Uri.EscapeDataString(templateKey.Trim())}";
        return SendJsonAuthorizedAsync<IReadOnlyList<EmailDeliveryLogDto>>(
            HttpMethod.Get,
            path,
            payload: null,
            ct);
    }

    public Task<EmailProviderSettingsDto> GetEmailProviderSettingsAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<EmailProviderSettingsDto>(HttpMethod.Get, "/api/email-settings", payload: null, ct);

    public Task<EmailProviderSettingsDto> UpdateEmailProviderSettingsAsync(
        UpdateEmailProviderSettingsRequestDto request,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<EmailProviderSettingsDto>(HttpMethod.Put, "/api/email-settings", request, ct);

    public Task<EmailProviderTestResultDto> TestEmailProviderAsync(
        string recipientEmail,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<EmailProviderTestResultDto>(
            HttpMethod.Post,
            "/api/email-settings/test",
            new TestEmailProviderRequestDto(recipientEmail),
            ct);

    public Task<UserDto> UpdateUserStatusAsync(Guid userId, bool isDisabled, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<UserDto>(HttpMethod.Patch, $"/api/users/{userId}/status", new UpdateUserStatusDto(isDisabled), ct);

    public Task<DeleteUserAccountResponseDto> DeleteUserAccountAsync(
        Guid userId,
        string? reason = null,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DeleteUserAccountResponseDto>(
            HttpMethod.Delete,
            $"/api/users/{userId}",
            new DeleteUserAccountRequestDto(reason),
            ct);

    public Task<UserDto> UpdateUserQuotaAsync(Guid userId, int maxHostQuota, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<UserDto>(HttpMethod.Patch, $"/api/users/{userId}/quota", new UpdateUserQuotaDto(maxHostQuota), ct);

    public Task<UserDto> UnlockUserAsync(Guid userId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<UserDto>(HttpMethod.Post, $"/api/users/{userId}/unlock", payload: null, ct);

    public Task<IReadOnlyList<ActivationKeySummaryDto>> ListActivationKeysAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<ActivationKeySummaryDto>>(HttpMethod.Get, "/api/activation-keys", payload: null, ct);

    public Task<ActivationKeyCreatedDto> CreateActivationKeyAsync(CreateActivationKeyRequestDto request, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<ActivationKeyCreatedDto>(HttpMethod.Post, "/api/activation-keys", request, ct);

    public Task<ActivationKeySummaryDto> RevokeActivationKeyAsync(Guid keyId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<ActivationKeySummaryDto>(HttpMethod.Post, $"/api/activation-keys/{keyId}/revoke", payload: null, ct);

    public async Task<UsernameAvailabilityDto> CheckUsernameAsync(
        string backendBaseUrl,
        string username,
        CancellationToken ct = default)
    {
        var baseUrl = string.IsNullOrWhiteSpace(backendBaseUrl) ? _backendBaseUrl : backendBaseUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException("The application server is not configured.");
        return await _httpClient.GetFromJsonAsync<UsernameAvailabilityDto>(
            $"{baseUrl}/api/auth/username-available?username={Uri.EscapeDataString(username.Trim())}",
            JsonOptions,
            ct)
            ?? new UsernameAvailabilityDto(false, "Username availability could not be checked.", username.Trim().ToLowerInvariant());
    }

    public async Task<RegisterAccountResponseDto> RegisterUserAccountAsync(
        string backendBaseUrl,
        RegisterAccountRequestDto request,
        CancellationToken ct = default)
    {
        var baseUrl = string.IsNullOrWhiteSpace(backendBaseUrl) ? _backendBaseUrl : backendBaseUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException("The application server is not configured.");

        using var res = await _httpClient.PostAsJsonAsync($"{baseUrl}/api/auth/register", request, JsonOptions, ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Account registration failed");
        }

        return await res.Content.ReadFromJsonAsync<RegisterAccountResponseDto>(JsonOptions, ct)
            ?? new RegisterAccountResponseDto(true, "Account created. Check your email to verify the address.");
    }

    public async Task<RegistrationStatusDto> GetRegistrationStatusAsync(
        string backendBaseUrl,
        string trackingToken,
        CancellationToken ct = default)
    {
        var baseUrl = string.IsNullOrWhiteSpace(backendBaseUrl) ? _backendBaseUrl : backendBaseUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(trackingToken))
            throw new InvalidOperationException("Registration tracking information is missing.");

        var url = $"{baseUrl}/api/auth/registration-status?token={Uri.EscapeDataString(trackingToken)}";
        return await _httpClient.GetFromJsonAsync<RegistrationStatusDto>(url, JsonOptions, ct)
            ?? throw new InvalidOperationException("Empty registration status response.");
    }

    public async Task<ActivateUserAccountResponseDto> ActivateUserAccountAsync(
        string backendBaseUrl,
        ActivateUserAccountRequestDto request,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(backendBaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Enter a valid server URL.");

        var normalizedBaseUrl = backendBaseUrl.Trim().TrimEnd('/');
        using var res = await _httpClient.PostAsJsonAsync(
            $"{normalizedBaseUrl}/api/auth/activate-account",
            request,
            JsonOptions,
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Account activation failed");
        }

        _backendBaseUrl = normalizedBaseUrl;
        var cfg = _configStore.Load();
        cfg.BackendBaseUrl = _backendBaseUrl;
        _configStore.Save(cfg);

        return await res.Content.ReadFromJsonAsync<ActivateUserAccountResponseDto>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Empty account activation response.");
    }

    public async Task<LoginResponseDto> ActivateControllerAccountAsync(
        ActivateControllerAccountRequestDto request,
        string? backendBaseUrl = null,
        CancellationToken ct = default)
    {
        var baseUrl = string.IsNullOrWhiteSpace(backendBaseUrl) ? _backendBaseUrl : backendBaseUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException("Backend base URL is required to activate a User account.");

        using var res = await _httpClient.PostAsJsonAsync($"{baseUrl}/api/auth/activate-controller", request, JsonOptions, ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "User activation failed");
        }

        return await res.Content.ReadFromJsonAsync<LoginResponseDto>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Empty response from POST /api/auth/activate-controller.");
    }

    public async Task<LoginResponseDto> ActivateAndSignInControllerAsync(
        string backendBaseUrl,
        ActivateControllerAccountRequestDto request,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(backendBaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Enter a valid Backend Server URL.");

        var normalizedBaseUrl = backendBaseUrl.Trim().TrimEnd('/');
        var auth = await ActivateControllerAccountAsync(request, normalizedBaseUrl, ct);

        _backendBaseUrl = normalizedBaseUrl;
        var cfg = _configStore.Load();
        cfg.BackendBaseUrl = _backendBaseUrl;
        _configStore.Save(cfg);

        if (auth.EmailVerificationRequired || string.IsNullOrWhiteSpace(auth.AccessToken))
        {
            StatusMessage?.Invoke(auth.Message ?? "User account created. Verify your email address before signing in.");
            return auth;
        }

        _controllerDeviceId = cfg.ControllerDeviceId;
        _controllerDeviceName = string.IsNullOrWhiteSpace(cfg.ControllerDeviceName)
            ? Environment.MachineName
            : cfg.ControllerDeviceName;
        _controllerKeyFingerprint = cfg.ControllerKeyFingerprint;

        _auth = auth;
        await _configStore.DiscoverRuntimeConfigAsync(_httpClient, _backendBaseUrl, _auth.AccessToken, ct);
        await EnsureControlHubConnectedAsync(ct);
        await RegisterCurrentControllerDeviceBestEffortAsync(ct);
        StatusMessage?.Invoke($"Activated and signed in as {_auth.Email} ({_auth.Role}) — User workstation trust: {_currentControllerTrustStatus}.");
        return _auth;
    }

    public Task<IReadOnlyList<AdminNetworkDeviceSummaryDto>> GetAdminNetworkDevicesAsync(string? search = null, CancellationToken ct = default)
    {
        var path = string.IsNullOrWhiteSpace(search)
            ? "/api/network/admin/devices"
            : $"/api/network/admin/devices?search={Uri.EscapeDataString(search.Trim())}";
        return SendJsonAuthorizedAsync<IReadOnlyList<AdminNetworkDeviceSummaryDto>>(HttpMethod.Get, path, payload: null, ct);
    }

    public Task<IReadOnlyList<NetworkHistoryEntryDto>> GetAdminNetworkHistoryAsync(
        Guid? hostDeviceId = null,
        Guid? controllerDeviceId = null,
        string? search = null,
        int limit = 200,
        CancellationToken ct = default)
    {
        var parts = new List<string> { $"limit={Math.Clamp(limit, 1, 500)}" };
        var effectiveDeviceId = hostDeviceId is Guid hid && hid != Guid.Empty ? hid : (controllerDeviceId is Guid cid && cid != Guid.Empty ? cid : (Guid?)null);
        if (effectiveDeviceId is Guid did) parts.Add($"deviceId={did}");
        if (!string.IsNullOrWhiteSpace(search)) parts.Add($"search={Uri.EscapeDataString(search.Trim())}");
        return SendJsonAuthorizedAsync<IReadOnlyList<NetworkHistoryEntryDto>>(HttpMethod.Get, $"/api/network/admin/history?{string.Join("&", parts)}", payload: null, ct);
    }

    public Task<NetworkRetentionPurgeResultDto> PurgeAdminNetworkHistoryAsync(int? retentionDays = null, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<NetworkRetentionPurgeResultDto>(HttpMethod.Post, "/api/network/admin/retention/purge", new NetworkRetentionPurgeRequestDto(retentionDays), ct);

    public Task<IReadOnlyList<ControllerSelfNetworkDto>> GetControllerSelfNetworkAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<ControllerSelfNetworkDto>>(HttpMethod.Get, "/api/network/controller/self", payload: null, ct);

    public Task<ControllerHostNetworkDto> GetControllerHostNetworkAsync(Guid deviceId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<ControllerHostNetworkDto>(HttpMethod.Get, $"/api/network/controller/hosts/{deviceId}", payload: null, ct);

    public Task<IReadOnlyList<PermissionDto>> GetPermissionsAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<PermissionDto>>(HttpMethod.Get, "/api/permissions", payload: null, ct);

    public Task<PermissionDto> UpsertPermissionAsync(UpsertPermissionDto request, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<PermissionDto>(HttpMethod.Put, "/api/permissions", request, ct);

    public Task<IReadOnlyList<AuditEventDto>> GetAuditEventsAsync(
        string? search = null,
        string? eventType = null,
        int limit = 250,
        CancellationToken ct = default)
    {
        var queryParts = new List<string> { $"limit={Math.Clamp(limit, 1, 500)}" };
        if (!string.IsNullOrWhiteSpace(search))
            queryParts.Add($"search={Uri.EscapeDataString(search.Trim())}");
        if (!string.IsNullOrWhiteSpace(eventType))
            queryParts.Add($"eventType={Uri.EscapeDataString(eventType.Trim())}");
        return SendJsonAuthorizedAsync<IReadOnlyList<AuditEventDto>>(
            HttpMethod.Get,
            $"/api/audit?{string.Join("&", queryParts)}",
            payload: null,
            ct);
    }

    public Task<IReadOnlyList<AuthenticationEventDto>> GetAuthEventsAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<AuthenticationEventDto>>(HttpMethod.Get, "/api/auth/events", payload: null, ct);

    public Task<IReadOnlyList<ControllerDeviceDto>> GetControllerDevicesAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<ControllerDeviceDto>>(HttpMethod.Get, "/api/controller-devices", payload: null, ct);

    public async Task<ControllerDeviceDto> RegisterCurrentControllerDeviceAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var appVersion = typeof(SessionClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3)
            ?? "1.0.0";
        var fp = string.IsNullOrWhiteSpace(_controllerKeyFingerprint) ? "legacy" : _controllerKeyFingerprint;
        var dto = await SendJsonAuthorizedAsync<ControllerDeviceDto>(
            HttpMethod.Post,
            "/api/controller-devices/register",
            new RegisterControllerDeviceRequestDto(
                _controllerDeviceId,
                _controllerDeviceName,
                Environment.OSVersion.VersionString,
                appVersion,
                fp),
            ct);

        _currentControllerDevice = dto;
        _currentControllerTrustStatus = dto.TrustStatus;
        return dto;
    }

    private async Task RegisterCurrentControllerDeviceBestEffortAsync(CancellationToken ct)
    {
        try
        {
            var registered = await RegisterCurrentControllerDeviceAsync(ct);
            PersistUserControllerDeviceId(registered.Id);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("(403)", StringComparison.Ordinal))
        {
            var msg = ex.Message;
            var isOwnershipConflict =
                msg.Contains("controller_owned_by_other_user", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("belongs to another user", StringComparison.OrdinalIgnoreCase);

            if (isOwnershipConflict && !string.IsNullOrWhiteSpace(_auth?.Email))
            {
                // This workstation's legacy device ID belongs to a different account on this PC.
                // Assign a dedicated ControllerDeviceId for the signed-in user rather than misreporting revocation.
                var dedicatedId = Guid.NewGuid();
                _controllerDeviceId = dedicatedId;
                PersistUserControllerDeviceId(dedicatedId);
                try
                {
                    await RegisterCurrentControllerDeviceAsync(ct);
                    return;
                }
                catch (InvalidOperationException retryEx) when (retryEx.Message.Contains("(403)", StringComparison.Ordinal)
                    && (retryEx.Message.Contains("revoked", StringComparison.OrdinalIgnoreCase)
                        || retryEx.Message.Contains("controller_revoked", StringComparison.OrdinalIgnoreCase)))
                {
                    _currentControllerTrustStatus = ControllerTrustStatus.Revoked;
                    StatusMessage?.Invoke("Warning: this User workstation has been revoked by an administrator.");
                    return;
                }
                catch
                {
                    _currentControllerTrustStatus = ControllerTrustStatus.PendingApproval;
                    return;
                }
            }

            if (msg.Contains("revoked", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("controller_revoked", StringComparison.OrdinalIgnoreCase))
            {
                _currentControllerTrustStatus = ControllerTrustStatus.Revoked;
                StatusMessage?.Invoke("Warning: this User workstation has been revoked by an administrator.");
            }
        }
        catch
        {
            // Older backend or transient issue; keep PendingApproval without blocking read-only diagnostics.
        }
    }

    private void PersistUserControllerDeviceId(Guid deviceId)
    {
        if (deviceId == Guid.Empty || string.IsNullOrWhiteSpace(_auth?.Email))
            return;
        try
        {
            var cfg = _configStore.Load();
            cfg.UserControllerDeviceIds ??= new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            if (!cfg.UserControllerDeviceIds.TryGetValue(_auth.Email, out var existing) || existing != deviceId)
            {
                cfg.UserControllerDeviceIds[_auth.Email] = deviceId;
                _configStore.Save(cfg);
            }
        }
        catch
        {
            // Best-effort local persistence.
        }
    }

    public async Task<LiveConnectionStatusDto> GetLiveStatusAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var path = _controllerDeviceId != Guid.Empty
            ? $"/api/health/live-status?controllerDeviceId={_controllerDeviceId:D}"
            : "/api/health/live-status";

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

        var dto = await SendJsonAuthorizedAsync<LiveConnectionStatusDto>(HttpMethod.Get, path, payload: null, timeoutCts.Token);
        if (Enum.TryParse<ControllerTrustStatus>(dto.ControllerTrustStatus, ignoreCase: true, out var parsedTrust))
        {
            _currentControllerTrustStatus = parsedTrust;
        }
        return dto;
    }

    public Task<DiagnosticRunDto> StartDiagnosticsRunAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DiagnosticRunDto>(HttpMethod.Post, "/api/diagnostics/runs", payload: new { }, ct);

    public Task<DiagnosticRunDto> GetDiagnosticsRunAsync(Guid runId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DiagnosticRunDto>(HttpMethod.Get, $"/api/diagnostics/runs/{runId:D}", payload: null, ct);

    public Task<DiagnosticRunDto> CancelDiagnosticsRunAsync(Guid runId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<DiagnosticRunDto>(HttpMethod.Post, $"/api/diagnostics/runs/{runId:D}/cancel", payload: new { }, ct);

    public async Task<ControllerDeviceDto> ApproveControllerDeviceAsync(Guid controllerDeviceId, CancellationToken ct = default)
    {
        var dto = await SendJsonAuthorizedAsync<ControllerDeviceDto>(
            HttpMethod.Post,
            $"/api/controller-devices/{controllerDeviceId}/approve",
            payload: null,
            ct);
        if (dto.Id == _controllerDeviceId)
        {
            _currentControllerDevice = dto;
            _currentControllerTrustStatus = dto.TrustStatus;
        }
        return dto;
    }

    public async Task<ControllerDeviceDto> RevokeControllerDeviceAsync(Guid controllerDeviceId, CancellationToken ct = default)
    {
        var dto = await SendJsonAuthorizedAsync<ControllerDeviceDto>(
            HttpMethod.Post,
            $"/api/controller-devices/{controllerDeviceId}/revoke",
            payload: null,
            ct);
        if (dto.Id == _controllerDeviceId)
        {
            _currentControllerDevice = dto;
            _currentControllerTrustStatus = dto.TrustStatus;
            await StopWebRtcMediaSessionAsync();
            _activeSessionId = null;
            _activeSessionPermissions = DevicePermission.None;
            SessionEnded?.Invoke("Current User workstation revoked by administrator.");
        }
        return dto;
    }

    public async Task<bool> IsStepUpRequiredAsync(CancellationToken ct = default)
    {
        if (_stepUpEnforced is bool cached)
            return cached;

        try
        {
            using var res = await _httpClient.GetAsync($"{_backendBaseUrl}/api/health", ct);
            if (!res.IsSuccessStatusCode)
                return false;

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var required = doc.RootElement.TryGetProperty("stepUpEnforced", out var value)
                && value.ValueKind == JsonValueKind.True;
            _stepUpEnforced = required;
            return required;
        }
        catch
        {
            return false;
        }
    }

    public async Task<ReauthenticateResponseDto> ReauthenticateStepUpAsync(
        string password,
        string? mfaCode = null,
        string? recoveryCode = null,
        CancellationToken ct = default)
    {
        var res = await SendJsonAuthorizedAsync<ReauthenticateResponseDto>(
            HttpMethod.Post,
            "/api/auth/reauthenticate",
            new ReauthenticateRequestDto(
                password,
                string.IsNullOrWhiteSpace(mfaCode) ? null : mfaCode.Trim(),
                string.IsNullOrWhiteSpace(recoveryCode) ? null : recoveryCode.Trim()),
            ct);
        if (res.Verified)
        {
            _stepUpValidUntilUtc = res.ValidUntilUtc;
            _stepUpToken = res.StepUpToken;
        }
        return res;
    }

    public Task<MfaEnrolResponseDto> EnrolMfaAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<MfaEnrolResponseDto>(HttpMethod.Post, "/api/auth/mfa/enrol", payload: null, ct);

    public async Task<MfaVerifyResponseDto> VerifyMfaAsync(string code, CancellationToken ct = default)
    {
        var res = await SendJsonAuthorizedAsync<MfaVerifyResponseDto>(HttpMethod.Post, "/api/auth/mfa/verify", new MfaVerifyRequestDto(code), ct);
        if (res.MfaEnabled && _auth is not null)
            _auth = _auth with { MfaEnabled = true };
        return res;
    }

    public async Task DisableMfaAsync(string password, string? code = null, string? recoveryCode = null, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        await SendJsonAuthorizedAsync<JsonElement>(
            HttpMethod.Post,
            "/api/auth/mfa/disable",
            new MfaDisableRequestDto(password, code, recoveryCode),
            ct);
        if (_auth is not null)
            _auth = _auth with { MfaEnabled = false };
    }

    public Task<MfaVerifyResponseDto> RegenerateRecoveryCodesAsync(string password, string code, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<MfaVerifyResponseDto>(
            HttpMethod.Post,
            "/api/auth/mfa/recovery-codes/regenerate",
            new MfaRecoveryRegenerateRequestDto(password, code),
            ct);

}
