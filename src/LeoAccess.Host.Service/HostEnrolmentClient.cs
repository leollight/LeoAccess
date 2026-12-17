using System.Net.Http.Json;
using System.Reflection;
using LeoAccess.Contracts.Devices;
using LeoAccess.Host.Service.Configuration;
using LeoAccess.Security;
using LeoAccess.Windows;

namespace LeoAccess.Host.Service;

public sealed record HostEnrolmentResult(
    DeviceDto Device,
    DeviceConfiguration Configuration,
    string PublicKeyFingerprint);

/// <summary>
/// Shared production host device enrolment client used by CLI enrolment and multi-endpoint integration verification.
/// </summary>
public static class HostEnrolmentClient
{
    public static async Task<HostEnrolmentResult> EnrolAsync(
        PortableDeviceConfigStore store,
        IDeviceIdentityService identityService,
        string serverUrl,
        string enrolmentToken,
        string? customDisplayName = null,
        string? machineHardwareIdOverride = null,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        var platformAssessment = WindowsPlatformCompatibility.Assess();
        if (!platformAssessment.IsPackageCompatible)
        {
            throw new InvalidOperationException($"Platform compatibility check failed: {platformAssessment.BlockReason}");
        }

        var (publicKeyBase64, protectedPrivateKey, fingerprint) = identityService.CreateDeviceKeyPair();
        var hardwareId = machineHardwareIdOverride
            ?? (OperatingSystem.IsWindows() ? WindowsAclSecurity.GetHashedMachineHardwareId() : null);
        var displayName = string.IsNullOrWhiteSpace(customDisplayName)
            ? Environment.MachineName
            : customDisplayName.Trim();

        var registrationPayload = new DeviceRegistrationDto(
            DisplayName: displayName,
            OperatingSystem: HostCapabilityHelper.BuildReportedOperatingSystemString(platformAssessment),
            AppVersion: typeof(HostWorker).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(HostWorker).Assembly.GetName().Version?.ToString()
                ?? "1.0.0",
            PublicKeyBase64: publicKeyBase64,
            EnrolmentToken: enrolmentToken.Trim(),
            Capabilities: HostCapabilityHelper.BuildDeviceCapabilities(platformAssessment),
            MachineHardwareId: hardwareId);

        var ownsClient = httpClient is null;
        var client = httpClient ?? new HttpClient { BaseAddress = new Uri(serverUrl.TrimEnd('/')), Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            if (client.BaseAddress is null)
                client.BaseAddress = new Uri(serverUrl.TrimEnd('/'));

            using var response = await client.PostAsJsonAsync("/api/devices/enrol", registrationPayload, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var errBody = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new HttpRequestException(
                    $"Enrolment failed ({(int)response.StatusCode}): {errBody}",
                    null,
                    response.StatusCode);
            }

            var registeredDevice = await EnrolmentResponseJson.ReadDeviceDtoAsync(response.Content, cancellationToken);
            if (registeredDevice is null || registeredDevice.Id == Guid.Empty)
            {
                throw new InvalidOperationException("Backend returned an invalid device registration payload.");
            }

            var identityPath = store.ResolveIdentityKeyFilePath();
            var config = store.LoadOrCreate();
            var existingIdentity = config.DeviceId is Guid existingDeviceId
                && existingDeviceId != Guid.Empty
                && File.Exists(string.IsNullOrWhiteSpace(config.IdentityFilePath) ? identityPath : config.IdentityFilePath);

            config.BackendBaseUrl = serverUrl.TrimEnd('/');
            config.DeviceId = registeredDevice.Id;
            config.DeviceDisplayName = registeredDevice.DisplayName;
            config.IdentityFilePath = string.IsNullOrWhiteSpace(config.IdentityFilePath) ? identityPath : config.IdentityFilePath;

            if (registeredDevice.IsRepeatInvitationApproval && existingIdentity)
            {
                // The backend keeps the old key active until the repeat request is approved.
                // Never overwrite the only local key with the unapproved one, or a rejected/
                // expired repeat request permanently locks the machine Host out.
                var stagedPath = store.ResolveStagedIdentityKeyFilePath();
                store.WriteProtectedIdentityKeyFile(stagedPath, protectedPrivateKey);
                config.StagedIdentityFilePath = stagedPath;
                config.StagedKeyFingerprint = fingerprint;
                config.PendingEnrolmentToken = null;
                store.Save(config);
                return new HostEnrolmentResult(registeredDevice, config, fingerprint);
            }

            store.WriteProtectedIdentityKeyFile(identityPath, protectedPrivateKey);
            config.PublicKeyFingerprint = registeredDevice.PublicKeyFingerprint;
            config.StagedIdentityFilePath = null;
            config.StagedKeyFingerprint = null;
            config.PendingEnrolmentToken = null;
            config.IdentityFilePath = identityPath;
            store.Save(config);

            return new HostEnrolmentResult(registeredDevice, config, fingerprint);
        }
        finally
        {
            if (ownsClient)
                client.Dispose();
        }
    }
}
