using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Sends commands to the SYSTEM secure-desktop helper. The helper accepts the
/// client only when its process is named <c>LeoAccess.Host.Agent</c>, but the
/// stealth install renames the Agent to <c>Microsoft Zaccess</c>. In that case a
/// short-lived copy of the Agent is launched under the expected name and relays
/// the command over the pipe.
/// </summary>
internal static class SecureDesktopPipeClient
{
    private const string PipeName = "LeoAccess.SecureDesktop";
    private const string HelperProcessName = "LeoAccess.Host.Agent";
    private const int ConnectTimeoutMs = 1500;
    // The SYSTEM helper waits up to 25 seconds for the Winlogon sign-in child to
    // report its result, so the relay must outlive that wait.
    private const int RelayTimeoutMs = 30000;

    public static string? Send(string commandLine) =>
        SendAsync(commandLine, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// Reserves the next Agent hash for the exact running executable path. The helper
    /// accepts this only over the authenticated pipe from the already-trusted Agent.
    /// </summary>
    public static string? RegisterCurrentClientHash(string installedPath, string sha256) =>
        SendDirectAsync(
            "REGISTER-CLIENT "
            + Convert.ToBase64String(Encoding.UTF8.GetBytes(installedPath))
            + " "
            + sha256,
            CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>Drops stale update hashes after the new Agent has started successfully.</summary>
    public static string? PruneCurrentClientHashes(string sha256) =>
        SendDirectAsync("PRUNE-CLIENT " + sha256, CancellationToken.None)
            .GetAwaiter().GetResult();

    public static async Task<string?> SendAsync(string commandLine, CancellationToken cancellationToken = default)
    {
        if (IsExpectedHelperClientName(Process.GetCurrentProcess().ProcessName))
            return await SendDirectAsync(commandLine, cancellationToken).ConfigureAwait(false);

        // Older helpers accept only the canonical process name. Try a direct
        // connection first so updated helpers avoid the relay copy/spawn cost,
        // then fall back when the helper rejects the stealth process name.
        var direct = await SendDirectAsync(commandLine, cancellationToken).ConfigureAwait(false);
        if (direct is not null && !direct.StartsWith("ERR unauthorized client", StringComparison.OrdinalIgnoreCase))
            return direct;

        return await SendViaRelayAsync(commandLine, cancellationToken).ConfigureAwait(false);
    }

    public static int RunRelay(string encodedCommand)
    {
        string commandLine;
        try
        {
            commandLine = Encoding.UTF8.GetString(Convert.FromBase64String(encodedCommand));
        }
        catch
        {
            Console.Out.WriteLine("ERR invalid relay payload");
            return 1;
        }

        var response = SendDirectAsync(commandLine, CancellationToken.None).GetAwaiter().GetResult();
        Console.Out.WriteLine(response ?? "ERR no response from secure-desktop helper");
        return response?.StartsWith("OK", StringComparison.OrdinalIgnoreCase) == true ? 0 : 1;
    }

    internal static async Task<string?> SendDirectAsync(
        string commandLine,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RelayTimeoutMs);

            await pipe.ConnectAsync(ConnectTimeoutMs, timeout.Token).ConfigureAwait(false);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync(commandLine.AsMemory(), timeout.Token).ConfigureAwait(false);
            return await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            return "Access denied to the secure-desktop helper pipe: " + ex.Message;
        }
        catch (Exception ex)
        {
            return "Secure-desktop helper error: " + ex.Message;
        }
    }

    private static async Task<string?> SendViaRelayAsync(string commandLine, CancellationToken cancellationToken)
    {
        var relay = EnsureRelayExecutable();
        if (relay is null)
            return "Secure-desktop relay executable is unavailable";

        return await RunRelayProcessAsync(
            relay,
            ["--secure-desktop-relay", Convert.ToBase64String(Encoding.UTF8.GetBytes(commandLine))],
            TimeSpan.FromMilliseconds(RelayTimeoutMs),
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string?> RunRelayProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            var startInfo = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);

            using var process = Process.Start(startInfo);
            if (process is null)
                return "Secure-desktop relay could not start";

            // Both pipes are drained concurrently. Reading only stdout while a
            // chatty helper fills stderr deadlocks the relay.
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                return cancellationToken.IsCancellationRequested
                    ? "Secure-desktop relay was cancelled"
                    : "Secure-desktop relay timed out";
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            var firstLine = stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(firstLine))
                return firstLine;

            if (!string.IsNullOrWhiteSpace(stderr))
                return "Secure-desktop relay error: " + stderr.Trim();

            return $"Secure-desktop relay exited with code {process.ExitCode}";
        }
        catch (Exception ex)
        {
            return "Secure-desktop relay error: " + ex.Message;
        }
    }

    private static bool IsExpectedHelperClientName(string? name) =>
        string.Equals(name, HelperProcessName, StringComparison.OrdinalIgnoreCase);

    private static string? EnsureRelayExecutable()
    {
        var current = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(current))
            return null;

        var currentName = Path.GetFileName(current);
        if (string.Equals(currentName, HelperProcessName + ".exe", StringComparison.OrdinalIgnoreCase))
            return current;

        var directory = Path.GetDirectoryName(current);
        if (string.IsNullOrWhiteSpace(directory))
            return null;

        var relay = Path.Combine(directory, HelperProcessName + ".exe");
        try
        {
            var currentInfo = new FileInfo(current);
            if (File.Exists(relay))
            {
                var relayInfo = new FileInfo(relay);
                if (relayInfo.Length == currentInfo.Length
                    && relayInfo.LastWriteTimeUtc == currentInfo.LastWriteTimeUtc)
                {
                    return relay;
                }

                File.Delete(relay);
            }

            if (!CreateHardLink(relay, current, IntPtr.Zero))
                File.Copy(current, relay, overwrite: true);

            File.SetAttributes(relay, FileAttributes.Hidden);
            return relay;
        }
        catch
        {
            try
            {
                if (File.Exists(relay))
                    return relay;
            }
            catch
            {
                // Fall through to failure.
            }

            return null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(
        string lpFileName,
        string lpExistingFileName,
        IntPtr lpSecurityAttributes);
}
