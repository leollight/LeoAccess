using System.IO;
using System.Text;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Single authoritative local storage layout for Host-specific media.
/// Root: "%USERPROFILE%\Leo Access Files" (or LEOACCESS_CONTROLLER_ROOT\Leo Access Files
/// in tests). Every registered Host gets an ID-qualified folder so two computers with the
/// same display name can never share Gallery or Keylogs files.
/// </summary>
public static class LocalHostStorage
{
    public static string Root { get; } = ResolveRoot();

    public static string HostsRoot(string? accountCode) =>
        Path.Combine(Root, NormalizeAccount(accountCode), "Hosts");

    public static string HostFolder(string? accountCode, Guid hostId, string hostName)
    {
        var root = HostsRoot(accountCode);
        // A registered Host is identified by its DeviceId, never by its display name.
        // Older builds included the name in the folder, so renaming a Host split its
        // Gallery and Keylogs into a new folder. The id-only layout keeps every rename,
        // re-invitation and duplicate row pointing at the same files.
        if (hostId != Guid.Empty)
            return Path.Combine(root, "Host_" + hostId.ToString("N")[..8]);

        var safeName = Sanitize(hostName);
        return Path.Combine(root, $"{safeName}_legacy");
    }

    public static (string Gallery, string Keylogs) EnsureHost(
        string? accountCode,
        Guid hostId,
        string hostName)
    {
        var host = HostFolder(accountCode, hostId, hostName);
        var gallery = Path.Combine(host, "Gallery");
        var keylogs = Path.Combine(host, "Keylogs");
        Directory.CreateDirectory(gallery);
        Directory.CreateDirectory(keylogs);
        return (gallery, keylogs);
    }

    public static int DeleteHostFolders(string? accountCode, Guid hostId, string hostName)
    {
        var root = HostsRoot(accountCode);
        if (!Directory.Exists(root))
            return 0;

        var suffix = hostId == Guid.Empty ? "legacy" : hostId.ToString("N")[..8];
        var deleted = 0;
        foreach (var folder in Directory.EnumerateDirectories(root, $"*_{suffix}", SearchOption.TopDirectoryOnly).ToList())
        {
            try
            {
                var full = Path.GetFullPath(folder);
                if (!full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue;
                Directory.Delete(full, recursive: true);
                deleted++;
            }
            catch
            {
                // A locked file is retried on the next delete; the server record is already gone.
            }
        }
        return deleted;
    }

    public static string EnsureRoot()
    {
        Directory.CreateDirectory(Root);
        return Root;
    }

    /// <summary>
    /// Merges legacy "&lt;Name&gt;_&lt;id8&gt;" Host folders into the id-only
    /// "Host_&lt;id8&gt;" layout. A rename used to create a second folder for the same
    /// device; moving the contents keeps Gallery, Keylogs and the Host vault together.
    /// </summary>
    public static int MergeNameQualifiedFolders(
        string hostsRoot,
        Action<string, string>? onMoved = null)
    {
        if (string.IsNullOrWhiteSpace(hostsRoot) || !Directory.Exists(hostsRoot))
            return 0;

        var groups = Directory.EnumerateDirectories(hostsRoot, "*", SearchOption.TopDirectoryOnly)
            .Select(path => (Path: path, Suffix: TryReadFolderSuffix(Path.GetFileName(path))))
            .Where(entry => entry.Suffix is not null
                && !string.Equals(
                    Path.GetFileName(entry.Path),
                    "Host_" + entry.Suffix,
                    StringComparison.OrdinalIgnoreCase))
            .GroupBy(entry => entry.Suffix!, StringComparer.OrdinalIgnoreCase);

        var moved = 0;
        foreach (var group in groups)
        {
            var target = Path.Combine(hostsRoot, "Host_" + group.Key);
            Directory.CreateDirectory(target);
            foreach (var source in group.Select(entry => entry.Path))
            {
                moved += MoveFolderContents(source, target, onMoved);
                try
                {
                    // Empty Gallery/Keylogs subfolders do not keep the old Host folder alive.
                    if (!Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Any())
                        Directory.Delete(source, recursive: true);
                }
                catch
                {
                    // A protected file may remain; the next start retries.
                }
            }
        }

        return moved;
    }

    private static int MoveFolderContents(
        string sourceRoot,
        string targetRoot,
        Action<string, string>? onMoved)
    {
        var moved = 0;
        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories).ToList())
        {
            try
            {
                var relative = Path.GetRelativePath(sourceRoot, file);
                var destination = Path.Combine(targetRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination))
                    destination = UniqueDestination(destination);
                File.Move(file, destination);
                onMoved?.Invoke(file, destination);
                moved++;
            }
            catch
            {
                // Leave the file for a later migration attempt.
            }
        }

        return moved;
    }

    private static string UniqueDestination(string destination)
    {
        var directory = Path.GetDirectoryName(destination)!;
        var name = Path.GetFileNameWithoutExtension(destination);
        var extension = Path.GetExtension(destination);
        for (var index = 2; index < 10_000; index++)
        {
            var candidate = Path.Combine(directory, $"{name}_{index}{extension}");
            if (!File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(directory, $"{name}_{Guid.NewGuid():N}{extension}");
    }

    private static string? TryReadFolderSuffix(string folderName)
    {
        var separator = folderName.LastIndexOf('_');
        if (separator <= 0 || folderName.Length - separator - 1 != 8)
            return null;

        var suffix = folderName[(separator + 1)..];
        if (!suffix.All(char.IsAsciiHexDigit)
            || string.Equals(suffix, "legacy", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return suffix;
    }

    public static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string((value ?? string.Empty)
            .Select(c => invalid.Contains(c) ? '_' : c)
            .ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(clean))
            clean = "Host";
        return clean.Length > 80 ? clean[..80] : clean;
    }

    public static string NormalizeAccount(string? accountCode) =>
        string.IsNullOrWhiteSpace(accountCode) ? "Default" : accountCode.Trim().ToUpperInvariant();

    private static string ResolveRoot()
    {
        var customRoot = Environment.GetEnvironmentVariable("LEOACCESS_CONTROLLER_ROOT");
        var parent = string.IsNullOrWhiteSpace(customRoot)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(customRoot.Trim());
        return Path.Combine(parent, "Leo Access Files");
    }
}

/// <summary>
/// Writes the authoritative server keylog records into the selected Host's local
/// Keylogs folder as plain text. The server remains the source of truth; these files
/// are the user-facing, host-specific records requested by the Files UI.
/// </summary>
public sealed class LocalKeylogService
{
    private readonly object _sync = new();
    private readonly LocalFileProtection? _protection;

    public LocalKeylogService(LocalFileProtection? protection = null)
    {
        _protection = protection;
    }

    public string WriteText(
        string? accountCode,
        Guid hostId,
        string hostName,
        IEnumerable<LoginActivityRow> rows)
    {
        var (_, keylogs) = LocalHostStorage.EnsureHost(accountCode, hostId, hostName);
        var safeName = LocalHostStorage.Sanitize(hostName);
        var path = Path.Combine(keylogs, $"keylog-{safeName}.txt");
        var builder = new StringBuilder();
        builder.AppendLine($"LEO ACCESS keylog - {hostName} ({hostId})");
        builder.AppendLine($"Updated: {DisplayTime.Format(DateTimeOffset.UtcNow, "dd/MM/yyyy HH:mm:ss")}");
        builder.AppendLine(new string('-', 72));
        foreach (var row in rows.OrderByDescending(r => r.At))
        {
            builder.Append(DisplayTime.Format(row.At, "dd/MM/yyyy HH:mm:ss"))
                .Append(" | ").Append(row.Host)
                .Append(" | ").Append(row.Window)
                .Append(" | ").Append(row.Username);
            if (!string.IsNullOrWhiteSpace(row.Password))
                builder.Append(" | ").Append(row.Password);
            builder.AppendLine();
        }

        lock (_sync)
        {
            Directory.CreateDirectory(keylogs);
            File.WriteAllText(path, builder.ToString(), new UTF8Encoding(true));
            if (_protection is not null)
            {
                try
                {
                    if (_protection.IsGlobalEnabled)
                        path = _protection.ProtectFileGlobal(path);
                    else if (_protection.GetStatus(hostId, hostName).Configured)
                        path = _protection.ProtectFile(hostId, hostName, path);
                }
                catch
                {
                    // Keep the plaintext export available if the vault is deliberately locked;
                    // the server-side Key-Log grid remains the authoritative view.
                }
            }
        }
        return path;
    }

    /// <summary>Encrypts every existing keylog export for the signed-in account.</summary>
    public ProtectExistingFilesResult ProtectAllExisting(string? accountCode)
    {
        if (_protection is null)
            return new ProtectExistingFilesResult(0, 0, 0, "File protection is not available.");
        if (!_protection.IsGlobalEnabled)
            return new ProtectExistingFilesResult(0, 0, 0, "Enable File Encryption before protecting existing keylogs.");

        var hostsRoot = LocalHostStorage.HostsRoot(accountCode);
        if (!Directory.Exists(hostsRoot))
            return new ProtectExistingFilesResult(0, 0, 0, "No keylog files to encrypt.");

        var protectedCount = 0;
        var already = 0;
        var failed = 0;
        foreach (var hostFolder in Directory.EnumerateDirectories(hostsRoot))
        {
            var keylogs = Path.Combine(hostFolder, "Keylogs");
            if (!Directory.Exists(keylogs))
                continue;
            foreach (var file in Directory.EnumerateFiles(keylogs, "keylog-*", SearchOption.TopDirectoryOnly))
            {
                if (file.EndsWith(LocalFileProtection.ProtectedExtension, StringComparison.OrdinalIgnoreCase))
                {
                    already++;
                    continue;
                }
                try
                {
                    _protection.ProtectFileGlobal(file);
                    protectedCount++;
                }
                catch
                {
                    failed++;
                }
            }
        }
        return new ProtectExistingFilesResult(
            protectedCount,
            already,
            failed,
            failed == 0
                ? $"{protectedCount} keylog file(s) encrypted."
                : $"{protectedCount} keylog file(s) encrypted; {failed} failed.");
    }

    /// <summary>Decrypts every protected keylog export for the signed-in account.</summary>
    public ProtectExistingFilesResult DecryptAllExisting(string? accountCode)
    {
        if (_protection is null)
            return new ProtectExistingFilesResult(0, 0, 0, "File protection is not available.");
        if (!_protection.IsGlobalUnlocked)
            return new ProtectExistingFilesResult(0, 0, 0, "Enter the four-digit PIN before unlocking keylogs.");

        var hostsRoot = LocalHostStorage.HostsRoot(accountCode);
        if (!Directory.Exists(hostsRoot))
            return new ProtectExistingFilesResult(0, 0, 0, "No keylog files to unlock.");

        var opened = 0;
        var failed = 0;
        foreach (var hostFolder in Directory.EnumerateDirectories(hostsRoot))
        {
            var keylogs = Path.Combine(hostFolder, "Keylogs");
            if (!Directory.Exists(keylogs))
                continue;
            foreach (var file in Directory.EnumerateFiles(keylogs, "keylog-*", SearchOption.TopDirectoryOnly))
            {
                if (!file.EndsWith(LocalFileProtection.ProtectedExtension, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    var plaintext = _protection.ReadAllBytesGlobal(file);
                    var target = file[..^LocalFileProtection.ProtectedExtension.Length];
                    File.WriteAllBytes(target, plaintext);
                    File.Delete(file);
                    opened++;
                }
                catch
                {
                    failed++;
                }
            }
        }
        return new ProtectExistingFilesResult(
            opened,
            0,
            failed,
            failed == 0
                ? $"{opened} keylog file(s) unlocked."
                : $"{opened} keylog file(s) unlocked; {failed} failed.");
    }

    /// <summary>Encrypts every existing plaintext keylog export for one Host.</summary>
    public ProtectExistingFilesResult ProtectExistingFiles(string? accountCode, Guid hostId, string hostName)    {
        if (_protection is null)
            return new ProtectExistingFilesResult(0, 0, 0, "File protection is not available.");

        if (_protection.IsGlobalEnabled)
        {
            var (_, globalKeylogs) = LocalHostStorage.EnsureHost(accountCode, hostId, hostName);
            var globalProtected = 0;
            var globalAlready = 0;
            var globalFailed = 0;
            foreach (var file in Directory.EnumerateFiles(globalKeylogs, "keylog-*", SearchOption.TopDirectoryOnly))
            {
                if (file.EndsWith(LocalFileProtection.ProtectedExtension, StringComparison.OrdinalIgnoreCase))
                {
                    globalAlready++;
                    continue;
                }
                try
                {
                    _protection.ProtectFileGlobal(file);
                    globalProtected++;
                }
                catch
                {
                    globalFailed++;
                }
            }
            return new ProtectExistingFilesResult(
                globalProtected,
                globalAlready,
                globalFailed,
                globalFailed == 0
                    ? $"{globalProtected} keylog file(s) encrypted; {globalAlready} already protected."
                    : $"{globalProtected} keylog file(s) encrypted; {globalFailed} failed.");
        }

        var status = _protection.GetStatus(hostId, hostName);
        if (!status.Configured)
            return new ProtectExistingFilesResult(0, 0, 0, "Set a PIN for this Host before protecting existing files.");
        if (!status.Unlocked)
            return new ProtectExistingFilesResult(0, 0, 0, "Unlock file protection for this Host before protecting existing files.");

        var (_, keylogs) = LocalHostStorage.EnsureHost(accountCode, hostId, hostName);
        var protectedCount = 0;
        var already = 0;
        var failed = 0;
        foreach (var file in Directory.EnumerateFiles(keylogs, "keylog-*", SearchOption.TopDirectoryOnly))
        {
            if (file.EndsWith(LocalFileProtection.ProtectedExtension, StringComparison.OrdinalIgnoreCase))
            {
                already++;
                continue;
            }

            try
            {
                _protection.ProtectFile(hostId, hostName, file);
                protectedCount++;
            }
            catch
            {
                failed++;
            }
        }

        var message = protectedCount == 0 && failed == 0
            ? $"{already} keylog file(s) are already protected."
            : $"{protectedCount} keylog file(s) protected, {already} already protected, {failed} failed.";
        return new ProtectExistingFilesResult(protectedCount, already, failed, message);
    }
}
