using System.IO;
using System.Text.Json;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Small per-user health beacon written by the running Agent and read by the
/// per-minute watchdog task. It lets the watchdog distinguish a healthy Agent
/// from a process that is still listed by Windows but no longer responsive.
/// </summary>
internal sealed record AgentHeartbeatSnapshot(
    DateTimeOffset At,
    string HubState,
    DateTimeOffset? LastHubConnectedAt);

internal static class AgentHeartbeat
{
    private const string FileName = "agent-heartbeat.json";

    public static string PathFor(AgentConfigStore store) =>
        Path.Combine(store.RootDir, FileName);

    public static void Write(
        AgentConfigStore store,
        string hubState,
        DateTimeOffset? lastHubConnectedAt)
    {
        try
        {
            Directory.CreateDirectory(store.RootDir);
            var path = PathFor(store);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var json = JsonSerializer.Serialize(new AgentHeartbeatSnapshot(
                DateTimeOffset.UtcNow,
                hubState ?? string.Empty,
                lastHubConnectedAt));
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // Health telemetry is best effort; it must never stop login capture.
        }
    }

    public static bool TryRead(AgentConfigStore store, out AgentHeartbeatSnapshot? snapshot)
    {
        snapshot = null;
        try
        {
            var path = PathFor(store);
            if (!File.Exists(path))
                return false;

            snapshot = JsonSerializer.Deserialize<AgentHeartbeatSnapshot>(File.ReadAllText(path));
            return snapshot is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns true when the process is present but its health beacon says it is
    /// hung, or when its signalling connection has been dead for too long.
    /// </summary>
    internal static bool ShouldRestartStaleAgent(
        DateTimeOffset now,
        DateTimeOffset processStartedAt,
        AgentHeartbeatSnapshot? heartbeat,
        TimeSpan staleAfter,
        TimeSpan hubDisconnectedAfter)
    {
        if (heartbeat is not null && heartbeat.At < processStartedAt.AddSeconds(-5))
        {
            // The beacon belongs to the previous process. Treat a freshly launched
            // Agent as starting rather than immediately killing it for a stale file.
            heartbeat = null;
        }

        if (heartbeat is null)
        {
            // Older Agents do not write the beacon. Give a new process a grace
            // period before replacing it, but recover an old hung process.
            return now - processStartedAt >= staleAfter;
        }

        if (now - heartbeat.At >= staleAfter)
            return true;

        var hubState = heartbeat.HubState?.Trim() ?? string.Empty;
        if (hubState.Equals("Connected", StringComparison.OrdinalIgnoreCase)
            || hubState.Equals("Connecting", StringComparison.OrdinalIgnoreCase)
            || hubState.Equals("Reconnecting", StringComparison.OrdinalIgnoreCase))
        {
            // Reconnecting is normally self-healing; only replace it when even the
            // last successful connection is far in the past.
            if (hubState.Equals("Connected", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var lastConnected = heartbeat.LastHubConnectedAt;
        if (lastConnected is null)
            return now - processStartedAt >= hubDisconnectedAfter;

        return now - lastConnected.Value >= hubDisconnectedAfter;
    }
}
