using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace LeoAccess.Windows;

/// <summary>
/// SYSTEM-owned allow-list for binaries that may talk to the secure-desktop pipe.
/// The elevated Host installer writes SHA-256 entries under ProgramData; the helper
/// verifies the connecting image against them. When the manifest is absent (older
/// installations) the helper keeps the previous path/name checks for compatibility.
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

    public static bool IsTrusted(string imagePath, out string detail)
    {
        detail = string.Empty;
        try
        {
            if (!File.Exists(ManifestPath))
            {
                detail = "client manifest not present (compatibility mode)";
                return true;
            }

            var manifest = LoadManifest();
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
            if (!string.Equals(actualHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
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

    public static bool TryWriteManifest(params string?[] executablePaths)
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

            var directory = Path.GetDirectoryName(ManifestPath)!;
            Directory.CreateDirectory(directory);
            ApplyDirectoryAcl(directory);

            var manifest = new TrustManifest { Clients = clients };
            var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
            var temp = ManifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, json);
            ApplyFileAcl(temp);
            File.Move(temp, ManifestPath, overwrite: true);

            lock (Gate)
            {
                _cached = null;
                _cachedWriteUtc = DateTime.MinValue;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static TrustManifest LoadManifest()
    {
        var writeUtc = File.GetLastWriteTimeUtc(ManifestPath);
        lock (Gate)
        {
            if (_cached is not null && _cachedWriteUtc == writeUtc)
                return _cached;

            var manifest = JsonSerializer.Deserialize<TrustManifest>(
                File.ReadAllText(ManifestPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? new TrustManifest();
            _cached = manifest;
            _cachedWriteUtc = writeUtc;
            return manifest;
        }
    }

    private static string ComputeSha256(string path)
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
    }
}
