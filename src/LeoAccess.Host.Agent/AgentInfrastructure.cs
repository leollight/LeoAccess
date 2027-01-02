using System.Diagnostics;
using System.IO;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Signalling;

namespace LeoAccess.Host.Agent;

public sealed class AgentOptions
{
    public string? ServerUrl { get; set; }
    public string? EnrolmentToken { get; set; }
    public bool Uninstall { get; set; }
    public bool Install { get; set; }
    public bool EnrolOnly { get; set; }
    public string? SourceDir { get; set; }
    public string? BootstrapFilePath { get; set; }
    public string? SourceDocPath { get; set; }
    public string? HandoffFilePath { get; set; }
    public bool AdoptInvite { get; set; }
    public bool ElevatedAttempt { get; set; }
    /// <summary>SHA-256 of the invitation's Host package, pinned for update verification.</summary>
    public string? PackageSha256 { get; set; }

    public static AgentOptions Parse(string[] args)
    {
        var options = new AgentOptions();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--server":
                    options.ServerUrl = i + 1 < args.Length ? args[++i] : null;
                    break;
                case "--enroll":
                case "--enrol":
                    options.EnrolmentToken = i + 1 < args.Length ? args[++i] : null;
                    break;
                case "--uninstall":
                    options.Uninstall = true;
                    break;
                case "--install":
                    options.Install = true;
                    break;
                case "--enrol-only":
                case "--enroll-only":
                    options.EnrolOnly = true;
                    break;
                case "--bootstrap":
                    options.BootstrapFilePath = i + 1 < args.Length ? args[++i] : null;
                    options.EnrolOnly = true;
                    break;
                case "--source":
                    options.SourceDir = i + 1 < args.Length ? args[++i] : null;
                    break;
                case "--source-doc":
                    options.SourceDocPath = i + 1 < args.Length ? args[++i] : null;
                    break;
                case "--handoff-file":
                    options.HandoffFilePath = i + 1 < args.Length ? args[++i] : null;
                    break;
                case "--adopt-invite":
                    options.AdoptInvite = true;
                    break;
                case "--elevated-attempt":
                    options.ElevatedAttempt = true;
                    break;
                case "--package-sha256":
                    options.PackageSha256 = i + 1 < args.Length ? args[++i] : null;
                    break;
            }
        }
        return options;
    }
}

public sealed class AgentConfig
{
    public string BackendBaseUrl { get; set; } = string.Empty;
    public Guid? DeviceId { get; set; }
    public string? DeviceDisplayName { get; set; }
    public string? PublicKeyFingerprint { get; set; }
    public string? IdentityFilePath { get; set; }
    public DateTimeOffset? EnrolledAt { get; set; }
    public string? PendingEnrolmentToken { get; set; }
    public string? StagedIdentityFilePath { get; set; }
    public string? StagedKeyFingerprint { get; set; }
    /// <summary>
    /// Originating local invitation artifacts (.docm/.rdinvite) and durable copies.
    /// Used by Control Panel uninstall to remove the source document as part of the
    /// complete Host wipe.
    /// </summary>
    public List<string> SourceInvitationFiles { get; set; } = new();

    /// <summary>
    /// Originating .docm files that must be silently removed after a successful Host
    /// install. Word may still hold a lock, so entries survive until the retry loop or
    /// the next reboot can delete them.
    /// </summary>
    public List<string> PendingSourceDocCleanupPaths { get; set; } = new();
}

/// <summary>Per-user agent configuration and secrets (no machine-wide state, no admin rights).</summary>
public sealed class AgentConfigStore
{
    /// <summary>Installed executable name presented to the Host and Control Panel.</summary>
    public const string AgentExecutableName = "Microsoft Zaccess.exe";
    public const string LegacyAgentExecutableName = "LeoAccess.Host.Agent.exe";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private const string ConfigMutexName = @"Local\LeoAccess.Host.AgentConfig";
    private const string IdentityMutexName = @"Local\LeoAccess.Host.DeviceIdentity";

    public string RootDir { get; }
    public string ProgramDir { get; }
    public string LogDir => Path.Combine(RootDir, "logs");
    public string ConfigPath => Path.Combine(RootDir, "agent-config.json");
    public string SecretsDir => Path.Combine(RootDir, "HostSecrets");
    public string IdentityPath => Path.Combine(SecretsDir, "device-identity.dat");
    public string StagedIdentityPath => Path.Combine(SecretsDir, "staged-identity.dat");

    public AgentConfigStore()
    {
        // Allows the Controller's built-in Test Remote Control host to run an isolated real agent
        // without touching the user's normal Host installation/config.
        var overrideRoot = Environment.GetEnvironmentVariable("LEOACCESS_AGENT_ROOT");
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            RootDir = Path.GetFullPath(overrideRoot.Trim());
            ProgramDir = Path.Combine(RootDir, "Programs");
            return;
        }

        RootDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LeoAccess");
        // Hide the Host executable in a deep, innocuous per-user cache folder. The
        // Agent's identity/config remain in the shared LeoAccess root.
        ProgramDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "Windows",
            "Caches",
            "MicrosoftZaccess");
    }

    public AgentConfig Load()
    {
        return WithMutex(LoadUnlocked);
    }

    public AgentConfig Update(Action<AgentConfig> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        return WithMutex(() =>
        {
            var config = LoadUnlocked();
            mutate(config);
            SaveUnlocked(config);
            return config;
        });
    }

    public byte[] ReadIdentity(string? path = null)
    {
        var target = string.IsNullOrWhiteSpace(path) ? IdentityPath : path;
        return ReadIdentityFile(target);
    }

    public static byte[] ReadIdentityFile(string path) =>
        WithMutex(() => File.ReadAllBytes(path), IdentityMutexName);

    public void WriteIdentity(byte[] protectedPrivateKey, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(protectedPrivateKey);
        var target = string.IsNullOrWhiteSpace(path) ? IdentityPath : path;
        WithMutex(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, protectedPrivateKey);
            File.Move(temp, target, overwrite: true);
            return true;
        }, IdentityMutexName);
    }

    private AgentConfig LoadUnlocked()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var config = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(ConfigPath), Json);
                if (config is not null)
                    return config;
            }
        }
        catch
        {
            // Corrupt config: start clean (agent re-enrols with a token if one is supplied).
        }

        return new AgentConfig();
    }

    public void Save(AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        WithMutex(() =>
        {
            SaveUnlocked(config);
            return true;
        });
    }

    private void SaveUnlocked(AgentConfig config)
    {
        Directory.CreateDirectory(RootDir);
        var temp = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(config, Json));
        File.Move(temp, ConfigPath, overwrite: true);
    }

    private static T WithMutex<T>(Func<T> action, string mutexName = ConfigMutexName)
    {
        using var configMutex = new Mutex(false, mutexName);
        var ownsMutex = false;
        try
        {
            try
            {
                ownsMutex = configMutex.WaitOne(TimeSpan.FromSeconds(10));
            }
            catch (AbandonedMutexException)
            {
                ownsMutex = true;
            }

            if (!ownsMutex)
                throw new TimeoutException($"Timed out acquiring cross-process mutex '{mutexName}'.");

            return action();
        }
        finally
        {
            if (ownsMutex)
            {
                try { configMutex.ReleaseMutex(); } catch { }
            }
        }
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(SecretsDir);
        Directory.CreateDirectory(LogDir);
    }
}

/// <summary>
/// Finds only the interactive, per-user Host Agent. The SYSTEM secure-desktop
/// helper ships as <c>LeoAccess.Host.Agent.exe</c> under ProgramData, so matching
/// by image name alone makes the watchdog believe a dead Agent is still running and
/// makes the installer kill the SYSTEM helper. Session, path and helper-root checks
/// keep the two processes strictly apart.
/// </summary>
internal static class AgentProcessLocator
{
    private static readonly string[] CandidateNames =
    {
        "Microsoft Zaccess",
        "LeoAccess.Host.Agent"
    };

    public static IReadOnlyList<Process> FindInteractiveAgentProcesses(
        string? expectedExecutablePath = null,
        bool includeCurrentProcess = false)
    {
        var current = Process.GetCurrentProcess();
        var sessionId = current.SessionId;
        var expected = NormalizePath(expectedExecutablePath);
        var helperRoot = NormalizeDirectory(AgentInstaller.GetSecureDesktopHelperRoot());
        var store = new AgentConfigStore();
        var programDir = NormalizeDirectory(store.ProgramDir);
        // Pre-1.3.x installs ran the Agent from %LOCALAPPDATA%\Programs\LeoAccess.
        var legacyProgramDir = NormalizeDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "LeoAccess"));

        var results = new List<Process>();
        foreach (var name in CandidateNames)
        {
            Process[] candidates;
            try
            {
                candidates = Process.GetProcessesByName(name);
            }
            catch
            {
                continue;
            }

            foreach (var process in candidates)
            {
                try
                {
                    if (!includeCurrentProcess && process.Id == current.Id)
                    {
                        process.Dispose();
                        continue;
                    }

                    if (process.SessionId != sessionId)
                    {
                        process.Dispose();
                        continue;
                    }

                    var path = TryGetExecutablePath(process);
                    if (path is not null && helperRoot is not null && IsUnder(path, helperRoot))
                    {
                        process.Dispose();
                        continue;
                    }

                    if (expected is not null
                        && !string.Equals(path, expected, StringComparison.OrdinalIgnoreCase)
                        && !(path is null && string.Equals(name, "Microsoft Zaccess", StringComparison.OrdinalIgnoreCase)))
                    {
                        process.Dispose();
                        continue;
                    }

                    var inKnownInstallDirectory =
                        (programDir is not null && IsUnder(path ?? string.Empty, programDir))
                        || (legacyProgramDir is not null && IsUnder(path ?? string.Empty, legacyProgramDir));
                    if (path is not null
                        && !inKnownInstallDirectory
                        && !string.Equals(path, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        process.Dispose();
                        continue;
                    }

                    results.Add(process);
                }
                catch
                {
                    try { process.Dispose(); } catch { }
                }
            }
        }

        return results
            .GroupBy(process => process.Id)
            .Select(group => group.First())
            .ToList();
    }

    public static bool IsInteractiveAgentPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            var full = Path.GetFullPath(path);
            var helperRoot = NormalizeDirectory(AgentInstaller.GetSecureDesktopHelperRoot());
            if (helperRoot is not null && IsUnder(full, helperRoot))
                return false;

            var store = new AgentConfigStore();
            var programDir = NormalizeDirectory(store.ProgramDir);
            var legacyProgramDir = NormalizeDirectory(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs",
                "LeoAccess"));
            var fileName = Path.GetFileName(full);
            if (!string.Equals(fileName, AgentConfigStore.AgentExecutableName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(fileName, AgentConfigStore.LegacyAgentExecutableName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return (programDir is null || IsUnder(full, programDir))
                || (legacyProgramDir is not null && IsUnder(full, legacyProgramDir));
        }
        catch
        {
            return false;
        }
    }

    private static string? TryGetExecutablePath(Process process)
    {
        try
        {
            return NormalizePath(process.MainModule?.FileName);
        }
        catch
        {
            // Access is denied for an elevated process. The caller falls back to the
            // stealth image name, which the SYSTEM helper never uses.
            return null;
        }
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch
        {
            return null;
        }
    }

    private static string? NormalizeDirectory(string? path)
    {
        var normalized = NormalizePath(path);
        return normalized?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsUnder(string path, string directory)
    {
        var full = NormalizePath(path);
        if (full is null)
            return false;
        return full.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || string.Equals(full, directory, StringComparison.OrdinalIgnoreCase);
    }
}

public static class AgentJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
}

/// <summary>Hidden rolling file logger (WinExe has no console). Redacts secrets.</summary>
public sealed class AgentLogger
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private readonly object _sync = new();
    private readonly AgentConfigStore _store = new();

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        try
        {
            lock (_sync)
            {
                _store.EnsureDirectories();
                var path = Path.Combine(_store.LogDir, "agent.log");
                var file = new FileInfo(path);
                if (file.Exists && file.Length > MaxBytes)
                {
                    var backup = Path.Combine(_store.LogDir, "agent.old.log");
                    if (File.Exists(backup))
                        File.Delete(backup);
                    File.Move(path, backup);
                }

                var line = $"{DateTimeOffset.UtcNow:u} [{level}] {Sanitize(message)}{Environment.NewLine}";
                File.AppendAllText(path, line);
            }
        }
        catch
        {
            // Logging must never take the agent down.
        }
    }

    private static string Sanitize(string text)
    {
        try
        {
            return LeoAccess.Security.AuditSecretRedactor.Sanitize(text);
        }
        catch
        {
            return text;
        }
    }
}

/// <summary>ECDSA P-256 device identity protected with DPAPI CurrentUser (per-user, no admin rights).</summary>
public sealed class AgentIdentityService
{
    private static readonly byte[] Entropy =
        System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("LeoAccess.Host.Agent.ECDSA.P256.v1"));

    public (string PublicKeyBase64, byte[] ProtectedPrivateKey, string Fingerprint) CreateKeyPair()
    {
        using var ecdsa = System.Security.Cryptography.ECDsa.Create(
            System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var publicKey = ecdsa.ExportSubjectPublicKeyInfo();
        var privateKey = ecdsa.ExportPkcs8PrivateKey();
        var protectedKey = System.Security.Cryptography.ProtectedData.Protect(
            privateKey, Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        return (Convert.ToBase64String(publicKey), protectedKey, ComputeFingerprint(publicKey));
    }

    public byte[] SignChallenge(byte[] protectedPrivateKey, byte[] nonce)
    {
        var privateKey = System.Security.Cryptography.ProtectedData.Unprotect(
            protectedPrivateKey, Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        using var ecdsa = System.Security.Cryptography.ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(privateKey, out _);
        return ecdsa.SignData(nonce, System.Security.Cryptography.HashAlgorithmName.SHA256);
    }

    public static string ComputeFingerprint(byte[] publicKey)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(publicKey);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
