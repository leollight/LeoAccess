using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using LeoAccess.Media.Windows;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Talks to the SYSTEM secure-desktop helper pipe. The Agent passes its own session id so the
/// helper spawns the Winlogon keylogger in the interactive session instead of session 0.
/// </summary>
internal static class SecureDesktopBridge
{
    private static readonly object Sync = new();
    private static DateTimeOffset _lastAttemptUtc = DateTimeOffset.MinValue;
    private static bool _lastResult;
    private static bool _lastReportedResult;

    /// <summary>
    /// Starts the SYSTEM input pump on the secure (UAC) desktop. The pump listens on the
    /// per-session pipe created by <see cref="SecureDesktopInputPump.PipeNameForSession"/>.
    /// </summary>
    public static bool EnsureInputPump(int sessionId, string pipeName, string authToken)
    {
        lock (Sync)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", "LeoAccess.SecureDesktop", PipeDirection.InOut);
                pipe.Connect(1500);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(pipeName));
                var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(authToken));
                writer.WriteLine($"INPUT {sessionId} Winlogon {payload} {token}");
                var response = reader.ReadLine();
                return response is not null
                    && response.StartsWith("OK", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }

    public static bool EnsureKeylog(AgentLogger? log)
    {
        lock (Sync)
        {
            var now = DateTimeOffset.UtcNow;
            if (now - _lastAttemptUtc < TimeSpan.FromSeconds(20))
                return _lastResult;
            _lastAttemptUtc = now;

            string? response = null;
            try
            {
                using var pipe = new NamedPipeClientStream(".", "LeoAccess.SecureDesktop", PipeDirection.InOut);
                pipe.Connect(1500);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                var activeDesktop = Win32MonitorEnumerator.GetInputDesktopName();
                var desktopName = string.IsNullOrWhiteSpace(activeDesktop) ? "Winlogon" : activeDesktop;
                writer.WriteLine("KEYLOG " + Process.GetCurrentProcess().SessionId + " " + desktopName);
                response = reader.ReadLine();
                _lastResult = response is not null
                    && response.StartsWith("OK", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                _lastResult = false;
                response ??= ex.GetType().Name + ": " + ex.Message;
            }

            if (_lastResult != _lastReportedResult && log is not null)
            {
                _lastReportedResult = _lastResult;
                if (_lastResult)
                    log.Info("Winlogon keylogger active for session " + Process.GetCurrentProcess().SessionId + ".");
                else
                    log.Warn("Winlogon keylogger helper unavailable: " + (response ?? "no response"));
            }

            return _lastResult;
        }
    }
}
