using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LeoAccess.Contracts.Devices;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Uploads keylog records produced by the SYSTEM Winlogon helper. The helper writes a shared
/// JSONL file because it has no device token; the per-user Agent owns uploads and retries.
/// </summary>
internal sealed class SecureKeylogImporter : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Func<IReadOnlyList<KeylogEntryDto>, Task<bool>> _upload;
    private readonly AgentLogger _log;
    private readonly Action<string>? _storeWindowsCredential;
    private readonly Func<bool>? _isSessionUnlocked;
    private readonly string _path;
    private readonly string _offsetPath;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private string? _pendingWindowsCredential;

    public SecureKeylogImporter(
        AgentConfigStore store,
        Func<IReadOnlyList<KeylogEntryDto>, Task<bool>> upload,
        AgentLogger log,
        Action<string>? storeWindowsCredential = null,
        Func<bool>? isSessionUnlocked = null)
    {
        _upload = upload;
        _log = log;
        _storeWindowsCredential = storeWindowsCredential;
        _isSessionUnlocked = isSessionUnlocked;
        _path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "LeoAccess",
            "secure-keylog.jsonl");
        _offsetPath = Path.Combine(store.RootDir, "secure-keylog.offset");
    }

    public void Start()
    {
        if (!OperatingSystem.IsWindows() || _loop is not null)
            return;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        long offset = ReadOffset();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (File.Exists(_path))
                {
                    var length = new FileInfo(_path).Length;
                    if (length < offset)
                        offset = 0;
                    if (length > offset)
                    {
                        string[] lines;
                        using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        {
                            stream.Seek(offset, SeekOrigin.Begin);
                            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                            var text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                            offset = stream.Position;
                            lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        }

                        var entries = new List<KeylogEntryDto>();
                        foreach (var line in lines)
                        {
                            try
                            {
                                var parsed = JsonSerializer.Deserialize<SecureDesktopKeylogLine>(line, Json);
                                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.Text))
                                {
                                    var window = string.IsNullOrWhiteSpace(parsed.Window)
                                        ? "Windows Lock Screen"
                                        : parsed.Window;
                                    if (string.Equals(parsed.Source, "Winlogon", StringComparison.OrdinalIgnoreCase)
                                        || window.Contains("Lock Screen", StringComparison.OrdinalIgnoreCase))
                                    {
                                        // Keep the latest Winlogon entry until the session is
                                        // actually unlocked. This avoids replacing a good
                                        // stored credential with a mistyped attempt while the
                                        // lock screen is still active.
                                        _pendingWindowsCredential = parsed.Text;
                                    }

                                    var at = parsed.At == default ? DateTimeOffset.UtcNow : parsed.At;
                                    var identityAt = parsed.At == default ? DateTimeOffset.UnixEpoch : parsed.At;
                                    // The Winlogon helper writes the raw sign-in text. The
                                    // Controller's Key-Log parser expects the structured
                                    // {u,p} payload used by the per-user auditor, so wrap it
                                    // here. Older already-uploaded raw rows are accepted by
                                    // LoginActivityRow as a compatibility fallback.
                                    var text = parsed.Text.TrimStart().StartsWith('{')
                                        ? parsed.Text
                                        : JsonSerializer.Serialize(new
                                        {
                                            u = parsed.Username ?? string.Empty,
                                            p = parsed.Text
                                        });
                                    entries.Add(new KeylogEntryDto(
                                        at,
                                        text,
                                        window,
                                        DeterministicEntryId(identityAt, window, text)));
                                }
                            }
                            catch
                            {
                                // Ignore a partial line; the next pass starts after the complete offset.
                            }
                        }

                        if (entries.Count > 0)
                        {
                            // The backend stores at most 500 records per request. Upload
                            // acknowledged chunks and only advance the file offset after every
                            // chunk succeeds; deterministic record Ids make a partial retry safe.
                            var allUploaded = true;
                            for (var index = 0; index < entries.Count; index += 500)
                            {
                                var chunk = entries
                                    .Skip(index)
                                    .Take(Math.Min(500, entries.Count - index))
                                    .ToArray();
                                if (await _upload(chunk).ConfigureAwait(false))
                                    continue;

                                allUploaded = false;
                                break;
                            }

                            if (allUploaded)
                            {
                                WriteOffset(offset);
                                _log.Info($"Uploaded {entries.Count} secure-desktop keylog entry(ies).");
                            }
                            else
                            {
                                offset = ReadOffset();
                            }
                        }

                        // The Windows PIN/password typed at the lock screen is the most
                        // authoritative remote-unlock credential. Persist it after the
                        // session actually unlocks so future Unlock presses use it.
                        if (!string.IsNullOrWhiteSpace(_pendingWindowsCredential)
                            && (_isSessionUnlocked?.Invoke() ?? true))
                        {
                            try
                            {
                                _storeWindowsCredential?.Invoke(_pendingWindowsCredential);
                                _log.Info(
                                    "Windows sign-in credential captured from secure keylog; " +
                                    $"stored for remote unlock (length {_pendingWindowsCredential.Length}).");
                            }
                            catch (Exception ex)
                            {
                                _log.Warn($"Failed to store the secure-keylog Windows credential: {ex.Message}");
                            }
                            _pendingWindowsCredential = null;
                        }

                        // Once every line is acknowledged and no pending credential remains,
                        // remove the plaintext transfer file. The SYSTEM helper recreates it
                        // with the restricted ACL on the next lock-screen key.
                        if (string.IsNullOrWhiteSpace(_pendingWindowsCredential)
                            && offset > 0
                            && File.Exists(_path)
                            && new FileInfo(_path).Length <= offset)
                        {
                            try
                            {
                                File.Delete(_path);
                                offset = 0;
                                WriteOffset(0);
                            }
                            catch
                            {
                                // The secure-desktop writer may still hold the file open.
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Warn($"Secure keylog import failed: {ex.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// A JSONL line is retried until its upload is acknowledged. Deriving the server Id
    /// from the immutable record makes that retry idempotent instead of storing a duplicate.
    /// </summary>
    private static Guid DeterministicEntryId(DateTimeOffset at, string window, string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{at:O}\n{window}\n{text}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    private long ReadOffset()
    {
        try
        {
            return File.Exists(_offsetPath) && long.TryParse(File.ReadAllText(_offsetPath), out var value)
                ? Math.Max(0, value)
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    private void WriteOffset(long offset)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_offsetPath)!);
            File.WriteAllText(_offsetPath, offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }

    private sealed record SecureDesktopKeylogLine(
        DateTimeOffset At,
        string Window,
        string Username,
        string Text,
        string Source);
}
