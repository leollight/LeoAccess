namespace LeoAccess.Backend.Services;

/// <summary>
/// Explicit allowlist for the universal Host fallback ZIP. Historical archives, debug symbols,
/// backups and unrelated executables are never included, and only the root release files plus
/// the Payload directory are enumerated (no recursive walk of the whole HostInstaller tree).
/// </summary>
public static class HostPackageArchive
{
    private static readonly string[] RootAllowlist =
    [
        "LeoAccess.Host.Installer.exe",
        "LeoAccess.Host.Service.exe",
        "LeoAccess.Host.Agent.exe",
        "LeoAccessHost-Setup.exe",
        "LeoAccess.Host.Agent.zip",
        "host-agent-manifest.json",
        "host-package-manifest.json",
        "version-manifest.json"
    ];

    private static readonly string[] ExcludedExtensions =
    [
        ".pdb", ".log", ".tmp", ".bak", ".old", ".rdinvite", ".key", ".pfx"
    ];

    public static IReadOnlyList<PackageFileEntry> SelectEntries(string hostDirectory)
    {
        var entries = new List<PackageFileEntry>();
        if (!Directory.Exists(hostDirectory))
            return entries;

        foreach (var fileName in RootAllowlist)
        {
            var path = Path.Combine(hostDirectory, fileName);
            if (File.Exists(path) && !IsExcluded(Path.GetFileName(path)))
                entries.Add(new PackageFileEntry(path, fileName));
        }

        var payloadDirectory = Path.Combine(hostDirectory, "Payload");
        if (Directory.Exists(payloadDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(
                         payloadDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(hostDirectory, file).Replace('\\', '/');
                if (IsExcluded(relative))
                    continue;
                entries.Add(new PackageFileEntry(file, relative));
            }
        }

        return entries
            .OrderBy(entry => entry.EntryName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool IsExcluded(string relativeOrFileName)
    {
        var normalized = relativeOrFileName.Replace('\\', '/');
        if (normalized.Contains("/agent-archives/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("agent-archives/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/backups/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("backups/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var name = Path.GetFileName(normalized);
        return ExcludedExtensions.Any(extension =>
            name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            || name.Contains(".bak-", StringComparison.OrdinalIgnoreCase));
    }
}
