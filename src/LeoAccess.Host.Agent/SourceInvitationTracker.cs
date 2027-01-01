using System.IO;
using System.IO.Compression;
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
