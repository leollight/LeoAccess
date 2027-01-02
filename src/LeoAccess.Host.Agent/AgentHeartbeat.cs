using System.IO;
using System.Text.Json;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Per-user health beacon written by the running Agent and read by the per-minute
/// watchdog. It records the exact interactive process and the last server-confirmed
/// acknowledgement so a Session-0 helper can never masquerade as the Host Agent.
/// </summary>
internal sealed record AgentHeartbeatSnapshot(
    DateTimeOffset At,
    int ProcessId,
    DateTimeOffset ProcessStartedAtUtc,
    string ExecutablePath,
    string HubState,
    DateTimeOffset? LastHubConnectedAt,
    DateTimeOffset? LastServerAckAt);

internal static class AgentHeartbeat
{
    private const string FileName = "agent-heartbeat.json";

    public static string PathFor(AgentConfigStore store) =>
        Path.Combine(store.RootDir, FileName);

    public static void Write(
        AgentConfigStore store,
        int processId,
        DateTimeOffset processStartedAtUtc,
        string? executablePath,
        string hubState,
        DateTimeOffset? lastHubConnectedAt,
        DateTimeOffset? lastServerAckAt)
    {
        try
        {
            Directory.CreateDirectory(store.RootDir);
            var path = PathFor(store);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var json = JsonSerializer.Serialize(new AgentHeartbeatSnapshot(
                DateTimeOffset.UtcNow,
                processId,
                processStartedAtUtc,
                executablePath ?? string.Empty,
                hubState ?? string.Empty,
                lastHubConnectedAt,
                lastServerAckAt));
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
    /// Returns true when the interactive Agent is missing, hung, or has a zombie
    /// signalling connection. A brief reconnect is tolerated while the last
    /// server acknowledgement is still recent.
    /// </summary>
    internal static bool ShouldRestartStaleAgent(
        DateTimeOffset now,
        DateTimeOffset processStartedAt,
        AgentHeartbeatSnapshot? heartbeat,
        TimeSpan staleAfter,
        TimeSpan hubDisconnectedAfter)
    {
        if (heartbeat is not null
            && heartbeat.ProcessStartedAtUtc != default
            && heartbeat.ProcessStartedAtUtc > processStartedAt)
        {
            processStartedAt = heartbeat.ProcessStartedAtUtc;
        }

        if (heartbeat is not null && heartbeat.At < processStartedAt.AddSeconds(-5))
        {
            // The beacon belongs to the previous process. A freshly launched Agent
            // must get a grace period instead of immediate replacement.
            heartbeat = null;
        }

        if (heartbeat is null)
            return now - processStartedAt >= staleAfter;

        if (now - heartbeat.At >= staleAfter)
            return true;

        // LastServerAckAt is updated only on a real server acknowledgement. This catches
        // a SignalR socket that still says Connected but whose server peer is gone.
        var lastAck = heartbeat.LastServerAckAt ?? heartbeat.LastHubConnectedAt;
        if (lastAck is null)
            return now - processStartedAt >= hubDisconnectedAfter;

        if (now - lastAck.Value >= hubDisconnectedAfter)
            return true;

        return false;
    }
}
