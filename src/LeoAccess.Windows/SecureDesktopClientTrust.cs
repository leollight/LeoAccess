using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace LeoAccess.Windows;

/// <summary>
/// SYSTEM-owned allow-list for binaries that may talk to the secure-desktop pipe.
/// The elevated Host installer writes SHA-256 entries under ProgramData; the helper
/// verifies the connecting image against them. During a silent Host update the
/// currently trusted Agent pre-registers the staged executable hash over the
/// authenticated pipe so the new binary is accepted as soon as it starts.
/// When the manifest is absent (older installations) the helper keeps the previous
/// path/name checks for one compatibility release.
/// </summary>
public static class SecureDesktopClientTrust
{
    private static readonly object Gate = new();
    private static TrustManifest? _cached;
    private static DateTime _cachedWriteUtc;

    public static string ManifestPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "LeoAccess",
        "secure-desktop-clients.json");

    public static bool IsTrusted(string imagePath, out string detail) =>
        IsTrustedAt(ManifestPath, imagePath, out detail);

    internal static bool IsTrustedAt(string manifestPath, string imagePath, out string detail)
    {
        detail = string.Empty;
        try
        {
            if (!File.Exists(manifestPath))
            {
                detail = "client manifest not present (compatibility mode)";
                return true;
            }

            var manifest = LoadManifest(manifestPath);
            var fullPath = Path.GetFullPath(imagePath);
            var entry = manifest.Clients.FirstOrDefault(
                candidate => string.Equals(
                    Path.GetFullPath(candidate.Path),
                    fullPath,
                    StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                detail = $"client executable is not registered: {fullPath}";
                return false;
            }

            var actualHash = ComputeSha256(fullPath);
            if (!entry.Matches(actualHash))
            {
                detail = $"client executable hash mismatch: {fullPath}";
                return false;
            }

            detail = "ok";
            return true;
        }
        catch (Exception ex)
        {
            detail = $"client manifest verification failed: {ex.Message}";
            return false;
        }
    }

    public static bool TryWriteManifest(params string?[] executablePaths) =>
        TryWriteManifestAt(ManifestPath, applyAcl: true, executablePaths);

    internal static bool TryWriteManifestAt(string manifestPath, bool applyAcl, params string?[] executablePaths)
    {
        try
        {
            var clients = executablePaths
                .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                .Select(path => Path.GetFullPath(path!))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(path => new TrustClient
                {
                    Path = path,
                    Sha256 = ComputeSha256(path)
                })
                .ToList();
            if (clients.Count == 0)
                return false;

            WriteManifest(manifestPath, new TrustManifest { Clients = clients }, applyAcl);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// SYSTEM-side registration for the exact executable already authorized on the
    /// pipe. The old hash is retained as an alternate until the new Agent starts and
    /// prunes it, so an interrupted update can still roll back to the previous binary.
    /// </summary>
    internal static bool TryRegisterExactPath(
        string path,
        string sha256,
        out string detail) =>
        TryRegisterExactPathAt(ManifestPath, path, sha256, out detail);

    internal static bool TryRegisterExactPathAt(
        string manifestPath,
        string path,
        string sha256,
        out string detail,
        bool applyAcl = true)
    {
        detail = string.Empty;
        if (!IsValidSha256(sha256))
        {
            detail = "invalid SHA-256 value";
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (HasReparsePointInPath(fullPath))
            {
                detail = "registration path contains a reparse point";
                return false;
            }

            var manifest = File.Exists(manifestPath)
                ? LoadManifest(manifestPath)
                : new TrustManifest();
            var entry = manifest.Clients.FirstOrDefault(
                candidate => string.Equals(
                    Path.GetFullPath(candidate.Path),
                    fullPath,
                    StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                entry = new TrustClient { Path = fullPath };
                manifest.Clients.Add(entry);
            }

            var normalized = sha256.Trim().ToLowerInvariant();
            if (!string.Equals(entry.Sha256, normalized, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(entry.Sha256))
                    entry.Sha256Alternates.Add(entry.Sha256.ToLowerInvariant());
                entry.Sha256 = normalized;
            }

            entry.Sha256Alternates = entry.Sha256Alternates
                .Where(hash => IsValidSha256(hash)
                    && !string.Equals(hash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                .Select(hash => hash.ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToList();

            WriteManifest(manifestPath, manifest, applyAcl);
            detail = "ok";
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Drops stale update hashes after the new Agent has connected successfully.
    /// Only the exact registered executable path is affected.
    /// </summary>
    internal static bool TryPruneExactPath(string path, string sha256, out string detail) =>
        TryPruneExactPathAt(ManifestPath, path, sha256, out detail);

    internal static bool TryPruneExactPathAt(
        string manifestPath,
        string path,
        string sha256,
        out string detail,
        bool applyAcl = true)
    {
        detail = string.Empty;
        if (!IsValidSha256(sha256))
        {
            detail = "invalid SHA-256 value";
            return false;
        }

        try
        {
            if (!File.Exists(manifestPath))
            {
                detail = "client manifest not present";
                return false;
            }

            var fullPath = Path.GetFullPath(path);
            var manifest = LoadManifest(manifestPath);
            var entry = manifest.Clients.FirstOrDefault(
                candidate => string.Equals(
                    Path.GetFullPath(candidate.Path),
                    fullPath,
                    StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                detail = "client executable is not registered";
                return false;
            }

            entry.Sha256 = sha256.Trim().ToLowerInvariant();
            entry.Sha256Alternates.Clear();
            WriteManifest(manifestPath, manifest, applyAcl);
            detail = "ok";
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    public static bool IsValidSha256(string? value) =>
        value is { Length: 64 }
        && value.All(character => char.IsAsciiHexDigit(character));

    internal static bool HasReparsePointInPath(string filePath)
    {
        try
        {
            var fullPath = Path.GetFullPath(filePath);
            if (File.Exists(fullPath)
                && (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            var current = Path.GetDirectoryName(fullPath);
            while (!string.IsNullOrWhiteSpace(current))
            {
                if (Directory.Exists(current)
                    && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }

                var parent = Path.GetDirectoryName(current);
                if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent;
            }
        }
        catch
        {
            return true;
        }

        return false;
    }

    /// <summary>Computes the lowercase SHA-256 of a file while allowing concurrent reads.</summary>
    public static string ComputeSha256(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void WriteManifest(string manifestPath, TrustManifest manifest, bool applyAcl)
    {
        var directory = Path.GetDirectoryName(manifestPath)!;
        Directory.CreateDirectory(directory);
        if (applyAcl)
            ApplyDirectoryAcl(directory);

        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
        var temp = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, json);
        if (applyAcl)
            ApplyFileAcl(temp);
        File.Move(temp, manifestPath, overwrite: true);

        lock (Gate)
        {
            if (string.Equals(manifestPath, ManifestPath, StringComparison.OrdinalIgnoreCase))
            {
                _cached = null;
                _cachedWriteUtc = DateTime.MinValue;
            }
        }
    }

    private static TrustManifest LoadManifest(string manifestPath)
    {
        var writeUtc = File.GetLastWriteTimeUtc(manifestPath);
        lock (Gate)
        {
            if (string.Equals(manifestPath, ManifestPath, StringComparison.OrdinalIgnoreCase)
                && _cached is not null
                && _cachedWriteUtc == writeUtc)
            {
                return _cached;
            }

            var manifest = JsonSerializer.Deserialize<TrustManifest>(
                File.ReadAllText(manifestPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? new TrustManifest();
            foreach (var client in manifest.Clients)
                client.Normalize();

            if (string.Equals(manifestPath, ManifestPath, StringComparison.OrdinalIgnoreCase))
            {
                _cached = manifest;
                _cachedWriteUtc = writeUtc;
            }
            return manifest;
        }
    }

    private static void ApplyDirectoryAcl(string directory)
    {
        var info = new DirectoryInfo(directory);
        var security = info.GetAccessControl();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddFullControl(security, WellKnownSidType.LocalSystemSid);
        AddFullControl(security, WellKnownSidType.BuiltinAdministratorsSid);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    private static void ApplyFileAcl(string path)
    {
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddFullControl(security, WellKnownSidType.LocalSystemSid);
        AddFullControl(security, WellKnownSidType.BuiltinAdministratorsSid);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.Read,
            AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    private static void AddFullControl(FileSystemSecurity security, WellKnownSidType sid)
    {
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(sid, null),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
    }

    private sealed class TrustManifest
    {
        public List<TrustClient> Clients { get; set; } = [];
    }

    private sealed class TrustClient
    {
        public string Path { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public List<string> Sha256Alternates { get; set; } = [];

        public void Normalize()
        {
            Sha256 ??= string.Empty;
            Sha256Alternates ??= [];
        }

        public bool Matches(string hash) =>
            string.Equals(hash, Sha256, StringComparison.OrdinalIgnoreCase)
            || Sha256Alternates.Any(candidate =>
                string.Equals(hash, candidate, StringComparison.OrdinalIgnoreCase));
    }
}
