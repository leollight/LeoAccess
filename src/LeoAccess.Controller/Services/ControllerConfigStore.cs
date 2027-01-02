using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Contracts.Input;
using LeoAccess.Security;

namespace LeoAccess.Controller.Services;

public sealed class ControllerConfiguration
{
    public const string DefaultBackendBaseUrl = "https://connect.leoaccess.online";
    public string BackendBaseUrl { get; set; } = DefaultBackendBaseUrl;
    public string? PreviousBackendBaseUrl { get; set; }
    public long LastAppliedConfigVersion { get; set; }
    public Guid ControllerDeviceId { get; set; } = Guid.Empty;
    public Dictionary<string, Guid> UserControllerDeviceIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string ControllerDeviceName { get; set; } = Environment.MachineName;
    public string ControllerPublicKeyBase64 { get; set; } = string.Empty;
    public string ControllerKeyFingerprint { get; set; } = string.Empty;
    public string Theme { get; set; } = "Light";
    public bool FirstRunCompleted { get; set; } = false;
    public string UpdateManifestUrl { get; set; } = string.Empty;
    public bool LegacyIpEndpointMigrationCompleted { get; set; }
    public string? DismissedUpdateVersion { get; set; }
    /// <summary>Downloaded but not yet applied update. Persisted so "Restart Later" never re-downloads.</summary>
    public string? StagedUpdateVersion { get; set; }
    public string? StagedUpdateSha256 { get; set; }
    public string? StagedPayloadDirectory { get; set; }
    public string? StagedRootDirectory { get; set; }
    public string PreferredRole { get; set; } = "ControlOthers";
    public bool RememberMeEnabled { get; set; } = false;
    public string RememberedEmail { get; set; } = string.Empty;
    public ControlMode LastControlMode { get; set; } = ControlMode.Shared;
    public bool LastPrivacyScreenEnabled { get; set; } = false;
    public string ControlModeShortcut { get; set; } = "Alt+M";
    public string ExitFullScreenShortcut { get; set; } = "Esc";
    public string PrivacyModeShortcut { get; set; } = "Alt+P";
    public string AudioToggleShortcut { get; set; } = "Alt+A";
    public string MicrophoneToggleShortcut { get; set; } = "Alt+V";
    public string CameraToggleShortcut { get; set; } = "Alt+C";
    public string DisconnectShortcut { get; set; } = "Alt+D";
    /// <summary>Last floating camera window bounds, restored across camera sessions.</summary>
    public double? CameraFloatingLeft { get; set; }
    public double? CameraFloatingTop { get; set; }
    public double? CameraFloatingWidth { get; set; }
    public double? CameraFloatingHeight { get; set; }
    public string[] ShortcutCardOrder { get; set; } =
    [
        "ControlMode", "ExitFullScreen", "PrivacyMode",
        "AudioToggle", "MicrophoneToggle", "CameraToggle", "Disconnect"
    ];
}

public sealed record RememberedSessionRecord(
    string BackendBaseUrl,
    string Email,
    string RefreshToken,
    DateTimeOffset SavedAtUtc);

public sealed record RememberedCredentialRecord(
    string BackendBaseUrl,
    string Identifier,
    string Password,
    DateTimeOffset SavedAtUtc);

public sealed class ControllerConfigStore
{
    // Historical production endpoint. Kept only to migrate saved configurations
    // written before the customer-specific IP was replaced by a DNS endpoint.
    private const string LegacyIpEndpoint = "https://132.145.31.227";
    private const string LegacyIpUpdateFeed = "https://132.145.31.227/api/updates/latest";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object ConfigSaveGate = new();
    private static readonly byte[] RememberMeEntropy = Encoding.UTF8.GetBytes("LeoAccess.Controller.RememberMe.v1");
    private static readonly byte[] RememberedCredentialEntropy = Encoding.UTF8.GetBytes("LeoAccess.Controller.RememberedCredentials.v1");
    private readonly string? _configFilePathOverride;

    public ControllerConfigStore()
        : this(configFilePathOverride: null)
    {
    }

    public ControllerConfigStore(string? configFilePathOverride)
    {
        _configFilePathOverride = string.IsNullOrWhiteSpace(configFilePathOverride)
            ? null
            : Path.GetFullPath(configFilePathOverride);
    }

    public string ResolveConfigPath()
    {
        if (_configFilePathOverride is null)
            return GetConfigPath();

        var dir = Path.GetDirectoryName(_configFilePathOverride);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        return _configFilePathOverride;
    }

    public string ResolveRememberedSessionPath() => ResolveConfigPath() + ".session.dat";

    public string ResolveRememberedCredentialsPath() => ResolveConfigPath() + ".credentials.dat";

    public static string ResolveDataDirectory()
    {
        var customRoot = Environment.GetEnvironmentVariable("LEOACCESS_CONTROLLER_ROOT");
        var dir = !string.IsNullOrWhiteSpace(customRoot)
            ? Path.GetFullPath(customRoot.Trim())
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LeoAccess");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string ResolveIsolatedInstanceSuffix()
    {
        var customRoot = Environment.GetEnvironmentVariable("LEOACCESS_CONTROLLER_ROOT");
        var rawInstance = Environment.GetEnvironmentVariable("LEOACCESS_CONTROLLER_INSTANCE");
        if (string.IsNullOrWhiteSpace(customRoot) || string.IsNullOrWhiteSpace(rawInstance))
            return string.Empty;

        var sanitized = new string(rawInstance.Trim().Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.').ToArray());
        return string.IsNullOrWhiteSpace(sanitized) ? string.Empty : $".{sanitized}";
    }

    public static string GetConfigPath()
    {
        return Path.Combine(ResolveDataDirectory(), "controller-config.json");
    }

    public ControllerConfiguration Load()
    {
        var path = ResolveConfigPath();
        ControllerConfiguration config;
        var changed = false;

        if (!File.Exists(path))
        {
            config = new ControllerConfiguration
            {
                ControllerDeviceId = Guid.NewGuid(),
                ControllerDeviceName = Environment.MachineName
            };
            changed = true;
        }
        else
        {
            config = JsonSerializer.Deserialize<ControllerConfiguration>(File.ReadAllText(path))
                ?? new ControllerConfiguration();

            if (config.ControllerDeviceId == Guid.Empty)
            {
                config.ControllerDeviceId = Guid.NewGuid();
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(config.ControllerDeviceName))
            {
                config.ControllerDeviceName = Environment.MachineName;
                changed = true;
            }
        }

        if (EnsureControllerIdentityInitialized(path, config))
            changed = true;

        if (!config.LegacyIpEndpointMigrationCompleted)
        {
            if (IsExactLegacyBackendEndpoint(config.BackendBaseUrl))
            {
                config.BackendBaseUrl = ControllerConfiguration.DefaultBackendBaseUrl;
                changed = true;
            }

            if (IsExactLegacyUpdateFeed(config.UpdateManifestUrl))
            {
                config.UpdateManifestUrl = $"{ControllerConfiguration.DefaultBackendBaseUrl}/api/updates/latest";
                changed = true;
            }

            MigrateRememberedEndpointRecords();
            config.LegacyIpEndpointMigrationCompleted = true;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(config.BackendBaseUrl))
        {
            config.BackendBaseUrl = ControllerConfiguration.DefaultBackendBaseUrl;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(config.UpdateManifestUrl))
        {
            config.UpdateManifestUrl = $"{config.BackendBaseUrl.TrimEnd('/')}/api/updates/latest";
            changed = true;
        }

        if (!Enum.IsDefined(config.LastControlMode))
        {
            config.LastControlMode = ControlMode.Shared;
            changed = true;
        }

        config.ExitFullScreenShortcut = NormalizeShortcut(config.ExitFullScreenShortcut, "Esc", ref changed);
        config.PrivacyModeShortcut = NormalizeShortcut(config.PrivacyModeShortcut, "Alt+P", ref changed);
        config.AudioToggleShortcut = NormalizeShortcut(config.AudioToggleShortcut, "Alt+A", ref changed);
        config.MicrophoneToggleShortcut = NormalizeShortcut(config.MicrophoneToggleShortcut, "Alt+V", ref changed);
        config.CameraToggleShortcut = NormalizeShortcut(config.CameraToggleShortcut, "Alt+C", ref changed);
        config.DisconnectShortcut = NormalizeShortcut(config.DisconnectShortcut, "Alt+D", ref changed);
        if (string.Equals((config.ControlModeShortcut ?? string.Empty).Trim(), "Alt+P", StringComparison.OrdinalIgnoreCase))
        {
            config.ControlModeShortcut = "Alt+M";
            changed = true;
        }
        else
        {
            config.ControlModeShortcut = NormalizeShortcut(config.ControlModeShortcut, "Alt+M", ref changed);
        }

        if (changed)
            Save(config);

        return config;
    }

    private static string NormalizeShortcut(string? value, string fallback, ref bool changed)
    {
        var candidate = value?.Trim();
        if (string.IsNullOrWhiteSpace(candidate)
            || !LeoAccess.Windows.ControlShortcutParser.TryParse(candidate, out _))
        {
            changed = true;
            return fallback;
        }

        return candidate;
    }

    private static bool IsExactLegacyBackendEndpoint(string? rawUrl) =>
        IsExactLegacyEndpoint(rawUrl, expectedPath: string.Empty);

    private static bool IsExactLegacyUpdateFeed(string? rawUrl) =>
        IsExactLegacyEndpoint(rawUrl, expectedPath: "/api/updates/latest");

    private static bool IsExactLegacyEndpoint(string? rawUrl, string expectedPath)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)
            || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.Port != 443
            || !string.Equals(uri.IdnHost, "132.145.31.227", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var normalized = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        if (!string.Equals(normalized, LegacyIpEndpoint, StringComparison.Ordinal))
            return false;

        return string.Equals(
            uri.AbsolutePath.TrimEnd('/'),
            expectedPath,
            StringComparison.Ordinal);
    }

    private void MigrateRememberedEndpointRecords()
    {
        var rememberedSession = LoadRememberedSession();
        if (rememberedSession is not null
            && IsExactLegacyBackendEndpoint(rememberedSession.BackendBaseUrl))
        {
            WriteRememberedSessionRecord(
                rememberedSession with { BackendBaseUrl = ControllerConfiguration.DefaultBackendBaseUrl });
        }

        var rememberedCredential = LoadRememberedCredentials();
        if (rememberedCredential is not null
            && IsExactLegacyBackendEndpoint(rememberedCredential.BackendBaseUrl))
        {
            WriteRememberedCredentialRecord(
                rememberedCredential with { BackendBaseUrl = ControllerConfiguration.DefaultBackendBaseUrl });
        }
    }

    private void WriteRememberedSessionRecord(RememberedSessionRecord record)
    {
        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        try
        {
            var protectedBytes = OperatingSystem.IsWindows()
                ? ProtectedData.Protect(plainBytes, RememberMeEntropy, DataProtectionScope.CurrentUser)
                : plainBytes;
            WriteProtectedFileAtomic(ResolveRememberedSessionPath(), protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private void WriteRememberedCredentialRecord(RememberedCredentialRecord record)
    {
        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        try
        {
            var protectedBytes = OperatingSystem.IsWindows()
                ? ProtectedData.Protect(plainBytes, RememberedCredentialEntropy, DataProtectionScope.CurrentUser)
                : plainBytes;
            WriteProtectedFileAtomic(ResolveRememberedCredentialsPath(), protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public void SaveRememberedCredentials(string backendBaseUrl, string identifier, string password)
    {
        if (string.IsNullOrWhiteSpace(backendBaseUrl)
            || string.IsNullOrWhiteSpace(identifier)
            || string.IsNullOrWhiteSpace(password))
            return;

        WriteRememberedCredentialRecord(new RememberedCredentialRecord(
            backendBaseUrl.TrimEnd('/'),
            identifier.Trim(),
            password,
            DateTimeOffset.UtcNow));

        var cfg = Load();
        cfg.RememberMeEnabled = true;
        cfg.RememberedEmail = identifier.Trim();
        Save(cfg);
    }

    public RememberedCredentialRecord? LoadRememberedCredentials()
    {
        var path = ResolveRememberedCredentialsPath();
        if (!File.Exists(path))
            return null;

        byte[]? plainBytes = null;
        try
        {
            var storedBytes = File.ReadAllBytes(path);
            plainBytes = OperatingSystem.IsWindows()
                ? ProtectedData.Unprotect(storedBytes, RememberedCredentialEntropy, DataProtectionScope.CurrentUser)
                : storedBytes;
            var record = JsonSerializer.Deserialize<RememberedCredentialRecord>(plainBytes, JsonOptions);
            if (record is null || string.IsNullOrWhiteSpace(record.Identifier) || string.IsNullOrWhiteSpace(record.Password))
                return null;
            return record;
        }
        catch
        {
            try { File.Delete(path); } catch { }
            return null;
        }
        finally
        {
            if (plainBytes is not null)
                CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public void ClearRememberedCredentials()
    {
        try
        {
            var path = ResolveRememberedCredentialsPath();
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }

        try
        {
            var cfg = Load();
            if (cfg.RememberMeEnabled)
            {
                cfg.RememberMeEnabled = false;
                cfg.RememberedEmail = string.Empty;
                Save(cfg);
            }
        }
        catch { }
    }

    public void ClearRememberedSessionToken()
    {
        try
        {
            var path = ResolveRememberedSessionPath();
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    /// <summary>
    /// Prompt 7: Stores a DPAPI-encrypted refresh token (ProtectedDataScope.CurrentUser) for Remember Me.
    /// Plaintext passwords are NEVER written to disk.
    /// </summary>
    public void SaveRememberedSession(string backendBaseUrl, string email, string refreshToken)
    {
        if (string.IsNullOrWhiteSpace(backendBaseUrl) || string.IsNullOrWhiteSpace(refreshToken))
            return;

        WriteRememberedSessionRecord(new RememberedSessionRecord(
            backendBaseUrl.TrimEnd('/'),
            email.Trim(),
            refreshToken.Trim(),
            DateTimeOffset.UtcNow));

        var cfg = Load();
        cfg.RememberMeEnabled = true;
        cfg.RememberedEmail = email.Trim();
        Save(cfg);
    }

    public RememberedSessionRecord? LoadRememberedSession()
    {
        var path = ResolveRememberedSessionPath();
        if (!File.Exists(path))
            return null;

        byte[]? plainBytes = null;
        try
        {
            var storedBytes = File.ReadAllBytes(path);
            plainBytes = OperatingSystem.IsWindows()
                ? ProtectedData.Unprotect(storedBytes, RememberMeEntropy, DataProtectionScope.CurrentUser)
                : storedBytes;
            var record = JsonSerializer.Deserialize<RememberedSessionRecord>(plainBytes, JsonOptions);
            if (record is null || string.IsNullOrWhiteSpace(record.RefreshToken) || string.IsNullOrWhiteSpace(record.BackendBaseUrl))
                return null;
            return record;
        }
        catch
        {
            ClearRememberedSession();
            return null;
        }
        finally
        {
            if (plainBytes is not null)
                CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public void ClearRememberedSession()
    {
        ClearRememberedSessionToken();
        ClearRememberedCredentials();
    }

    private static bool EnsureControllerIdentityInitialized(string configFilePath, ControllerConfiguration config)
    {
        var keyFilePath = configFilePath + ".key.dat";
        if (!string.IsNullOrWhiteSpace(config.ControllerPublicKeyBase64)
            && !string.IsNullOrWhiteSpace(config.ControllerKeyFingerprint)
            && File.Exists(keyFilePath))
        {
            return false;
        }

        var identityService = new DeviceIdentityService();
        var (publicKeyBase64, protectedPrivateKey, fingerprint) = identityService.CreateDeviceKeyPair();
        try
        {
            File.WriteAllBytes(keyFilePath, protectedPrivateKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedPrivateKey);
        }

        config.ControllerPublicKeyBase64 = publicKeyBase64;
        config.ControllerKeyFingerprint = fingerprint;
        return true;
    }

    private static void WriteProtectedFileAtomic(string path, byte[] bytes)
    {
        var tempPath = path + ".tmp";
        lock (ConfigSaveGate)
        {
            try
            {
                File.WriteAllBytes(tempPath, bytes);
                File.Move(tempPath, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
    }

    public void Save(ControllerConfiguration config)
    {
        var path = ResolveConfigPath();
        var tempPath = path + ".tmp";
        lock (ConfigSaveGate)
        {
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(JsonSerializer.Serialize(config, JsonOptions));
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, path, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort temp-file cleanup.
                }
            }
        }
    }

    public async Task<RuntimeConfigurationDto> DiscoverRuntimeConfigAsync(
        HttpClient httpClient,
        string backendBaseUrl,
        string accessToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(backendBaseUrl) || !Uri.TryCreate(backendBaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Enter a valid Backend Server URL in LEO ACCESS settings before connecting.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{backendBaseUrl.TrimEnd('/')}/api/config/runtime");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();

        var dto = await res.Content.ReadFromJsonAsync<RuntimeConfigurationDto>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("Backend returned an empty runtime configuration.");

        return dto;
    }
}
