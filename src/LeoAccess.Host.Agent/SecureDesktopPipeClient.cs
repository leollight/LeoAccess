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

    public static string? Send(string commandLine)
    {
        if (IsExpectedHelperClientName(Process.GetCurrentProcess().ProcessName))
            return SendDirect(commandLine);

        // Older helpers accept only the canonical process name. Try a direct
        // connection first so updated helpers avoid the relay copy/spawn cost,
        // then fall back when the helper rejects the stealth process name.
        var direct = SendDirect(commandLine);
        if (direct is not null && !direct.StartsWith("ERR unauthorized client", StringComparison.OrdinalIgnoreCase))
            return direct;

        return SendViaRelay(commandLine);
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

        var response = SendDirect(commandLine);
        Console.Out.WriteLine(response ?? "ERR no response from secure-desktop helper");
        return response?.StartsWith("OK", StringComparison.OrdinalIgnoreCase) == true ? 0 : 1;
    }

    internal static string? SendDirect(string commandLine)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            pipe.Connect(ConnectTimeoutMs);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            writer.WriteLine(commandLine);
            return reader.ReadLine();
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

    private static string? SendViaRelay(string commandLine)
    {
        var relay = EnsureRelayExecutable();
        if (relay is null)
            return "Secure-desktop relay executable is unavailable";

        try
        {
            var startInfo = new ProcessStartInfo(relay)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("--secure-desktop-relay");
            startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes(commandLine)));

            using var process = Process.Start(startInfo);
            if (process is null)
                return "Secure-desktop relay could not start";

            var responseTask = process.StandardOutput.ReadLineAsync();
            if (!responseTask.Wait(RelayTimeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return "Secure-desktop relay timed out";
            }

            return responseTask.Result;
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
