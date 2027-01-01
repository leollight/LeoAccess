using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Records the local invitation artifacts that caused a Host install. The uninstaller
/// uses this list to remove the originating document/handoff file as part of the Host
/// wipe without ever touching an arbitrary user document.
/// </summary>
public static class SourceInvitationTracker
{
    private const string SourceRegistryPath = @"Software\LeoAccess";
    private const string SourceRegistryValue = "SourceInvitationFiles";
    private const int MaxTrackedFiles = 24;

    public static void Record(AgentConfig config, AgentOptions options, AgentLogger? log = null, bool mirror = true)
    {
        ArgumentNullException.ThrowIfNull(config);
        var candidates = new[] { options.SourceDocPath, options.HandoffFilePath }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!.Trim().Trim('"'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0)
            return;

        var tracked = new List<string>(config.SourceInvitationFiles ?? new List<string>());
        var sourceDir = Path.Combine(new AgentConfigStore().RootDir, "InvitationSources");
        foreach (var candidate in candidates)
        {
            if (!TryValidate(candidate, out var fullPath))
            {
                log?.Warn($"Ignored invalid source invitation path '{candidate}'.");
                continue;
            }

            AddDistinct(tracked, fullPath);
            try
            {
                Directory.CreateDirectory(sourceDir);
                var bytes = ReadAllBytesShared(fullPath);
                var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                var copyPath = Path.Combine(sourceDir, $"invitation-{hash[..16]}{Path.GetExtension(fullPath).ToLowerInvariant()}");
                if (!File.Exists(copyPath))
                    File.WriteAllBytes(copyPath, bytes);
                AddDistinct(tracked, copyPath);
            }
            catch (Exception ex)
            {
                log?.Warn($"Could not preserve a copy of invitation artifact '{fullPath}': {ex.Message}");
            }
        }

        config.SourceInvitationFiles = tracked
            .Take(MaxTrackedFiles)
            .ToList();
        if (mirror)
            Mirror(tracked, log);
    }

    /// <summary>
    /// Queues only the originating local .docm for post-install deletion. The path must
    /// be fully qualified, end in .docm and contain the LeoAccess invitation marker.
    /// </summary>
    public static void QueueDocmCleanup(AgentConfig config, AgentOptions options, AgentLogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var candidate = options.SourceDocPath?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(candidate))
            return;

        try
        {
            if (!Path.IsPathFullyQualified(candidate)
                || !candidate.EndsWith(".docm", StringComparison.OrdinalIgnoreCase)
                || !File.Exists(candidate)
                || !LooksLikeInvitationDocm(candidate))
            {
                log?.Warn($"Ignored non-invitation source document for cleanup: '{candidate}'.");
                return;
            }

            var fullPath = Path.GetFullPath(candidate);
            var pending = new List<string>(config.PendingSourceDocCleanupPaths ?? new List<string>());
            AddDistinct(pending, fullPath);
            config.PendingSourceDocCleanupPaths = pending;
        }
        catch (Exception ex)
        {
            log?.Warn($"Could not queue source document cleanup for '{candidate}': {ex.Message}");
        }
    }

    /// <summary>
    /// Deletes unlocked tracked .docm files immediately and keeps locked files queued.
    /// Locked files are also scheduled with MoveFileEx(MOVEFILE_DELAY_UNTIL_REBOOT).
    /// Returns true when the pending list changed and should be persisted.
    /// </summary>
    public static bool CleanupPendingSourceDocs(
        AgentConfig config,
        AgentLogger? log = null,
        bool scheduleReboot = true)
    {
        ArgumentNullException.ThrowIfNull(config);
        var pending = config.PendingSourceDocCleanupPaths ?? new List<string>();
        var remaining = new List<string>();
        var changed = false;

        foreach (var path in pending.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                changed = true;
                continue;
            }

            try
            {
                if (!File.Exists(path))
                {
                    changed = true;
                    continue;
                }

                if (!path.EndsWith(".docm", StringComparison.OrdinalIgnoreCase)
                    || !LooksLikeInvitationDocm(path))
                {
                    // A Word lock can prevent opening the package. Keep it queued instead
                    // of discarding a valid invitation document.
                    if (IsFileLocked(path))
                    {
                        remaining.Add(path);
                        continue;
                    }

                    // Never delete an arbitrary Word document that happens to share a path.
                    log?.Warn($"Removed invalid pending invitation document path '{path}'.");
                    changed = true;
                    continue;
                }

                try
                {
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                    File.Delete(path);
                    changed = true;
                    log?.Info($"Deleted source invitation document '{path}'.");
                }
                catch (IOException)
                {
                    remaining.Add(path);
                    if (scheduleReboot && ScheduleDeleteOnReboot(path))
                        log?.Info($"Source invitation document is locked; scheduled for deletion on reboot: '{path}'.");
                }
                catch (UnauthorizedAccessException)
                {
                    remaining.Add(path);
                    if (scheduleReboot && ScheduleDeleteOnReboot(path))
                        log?.Info($"Source invitation document is locked; scheduled for deletion on reboot: '{path}'.");
                }
            }
            catch (Exception ex)
            {
                remaining.Add(path);
                log?.Warn($"Source document cleanup will retry for '{path}': {ex.Message}");
            }
        }

        var normalized = remaining
            .Select(path => Path.GetFullPath(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!normalized.SequenceEqual(pending, StringComparer.OrdinalIgnoreCase))
        {
            config.PendingSourceDocCleanupPaths = normalized;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Removes the macro worker folders and provider-launcher staging folders left in
    /// %TEMP% after installation. Only LeoAccess-named folders are touched.
    /// </summary>
    public static void CleanupMacroTempFolders(AgentLogger? log = null)
    {
        try
        {
            var temp = Path.GetTempPath();
            foreach (var dir in Directory.EnumerateDirectories(temp, "LeoAccessDocm-*"))
                TryDeleteDirectory(dir, log);
            foreach (var name in new[] { "LeoAccessSetup", "LeoAccess-Setup" })
            {
                var dir = Path.Combine(temp, name);
                if (Directory.Exists(dir))
                    TryDeleteDirectory(dir, log);
            }
            // ProviderLauncher uses an innocuous ~<random> folder. Only claim it when
            // it contains the expected agent payload.
            foreach (var dir in Directory.EnumerateDirectories(temp, "~*"))
            {
                if (File.Exists(Path.Combine(dir, "payload.zip"))
                    || File.Exists(Path.Combine(dir, "agent", "LeoAccess.Host.Agent.exe")))
                {
                    TryDeleteDirectory(dir, log);
                }
            }
        }
        catch (Exception ex)
        {
            log?.Warn($"Macro temp cleanup skipped: {ex.Message}");
        }
    }

    private static void TryDeleteDirectory(string path, AgentLogger? log)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            log?.Warn($"Could not remove temporary folder '{path}': {ex.Message}");
        }
    }

    private static bool IsFileLocked(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool ScheduleDeleteOnReboot(string path)
    {
        try
        {
            return MoveFileEx(Path.GetFullPath(path), null, MoveFileDelayUntilReboot);
        }
        catch
        {
            return false;
        }
    }

    private const int MoveFileDelayUntilReboot = 0x4;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFileName, string? newFileName, int flags);

    public static IReadOnlyList<string> GetTrackedFiles(AgentConfig? config = null)
    {
        var result = new List<string>();
        foreach (var path in config?.SourceInvitationFiles ?? new List<string>())
            AddDistinct(result, path);

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SourceRegistryPath);
            if (key?.GetValue(SourceRegistryValue) is string[] registryValues)
            {
                foreach (var path in registryValues)
                    AddDistinct(result, path);
            }
        }
        catch
        {
            // Registry mirror is best effort.
        }

        try
        {
            var machinePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "LeoAccess",
                "source-invitations.json");
            if (File.Exists(machinePath))
            {
                foreach (var path in JsonSerializer.Deserialize<List<string>>(File.ReadAllText(machinePath)) ?? [])
                    AddDistinct(result, path);
            }
        }
        catch
        {
            // ProgramData mirror is best effort.
        }

        return result;
    }

    private static void Mirror(IReadOnlyList<string> files, AgentLogger? log)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SourceRegistryPath, writable: true);
            key?.SetValue(SourceRegistryValue, files.ToArray(), RegistryValueKind.MultiString);
        }
        catch (Exception ex)
        {
            log?.Warn($"Could not mirror source invitation paths to HKCU: {ex.Message}");
        }

        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "LeoAccess");
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, "source-invitations.json"),
                JsonSerializer.Serialize(files, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // ProgramData is only writable by an elevated Agent/installer. The HKCU and
            // per-user config copies remain authoritative for a normal Control Panel remove.
        }
    }

    private static bool TryValidate(string path, out string fullPath)
    {
        fullPath = string.Empty;
        try
        {
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
                return false;
            fullPath = Path.GetFullPath(path);
            if ((File.GetAttributes(fullPath) & FileAttributes.Directory) != 0)
            {
                fullPath = string.Empty;
                return false;
            }

            var ext = Path.GetExtension(fullPath).ToLowerInvariant();
            return ext switch
            {
                ".docm" => LooksLikeInvitationDocm(fullPath),
                ".rdinvite" => LooksLikeHandoff(fullPath),
                ".exe" => Path.GetFileName(fullPath).Contains("LeoAccess", StringComparison.OrdinalIgnoreCase)
                          || Path.GetFileName(fullPath).Contains("zacess", StringComparison.OrdinalIgnoreCase)
                          || Path.GetFileName(fullPath).Contains("Zaccess", StringComparison.OrdinalIgnoreCase),
                ".zip" => Path.GetFileName(fullPath).Contains("LeoAccess", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }
        catch
        {
            fullPath = string.Empty;
            return false;
        }
    }

    private static bool LooksLikeInvitationDocm(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            foreach (var entry in zip.Entries)
            {
                if (entry.Length is <= 0 or > 16 * 1024 * 1024)
                    continue;
                using var entryStream = entry.Open();
                using var memory = new MemoryStream();
                entryStream.CopyTo(memory);
                if (ContainsMarker(memory.ToArray(), "DocRevision")
                    || ContainsMarker(memory.ToArray(), "LeoAccessLauncher"))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool LooksLikeHandoff(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            return text.Contains("enrolmentToken", StringComparison.OrdinalIgnoreCase)
                || text.Contains("backendBaseUrl", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool ContainsMarker(byte[] bytes, string marker)
    {
        var needle = Encoding.UTF8.GetBytes(marker);
        return bytes.AsSpan().IndexOf(needle) >= 0;
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static void AddDistinct(List<string> files, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            var full = Path.GetFullPath(path);
            if (!files.Contains(full, StringComparer.OrdinalIgnoreCase))
                files.Add(full);
        }
        catch
        {
            // Ignore malformed paths.
        }
    }
}
