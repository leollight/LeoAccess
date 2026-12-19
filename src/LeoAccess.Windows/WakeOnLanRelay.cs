using System.Net;
using System.Net.Sockets;
using LeoAccess.Contracts.Devices;

namespace LeoAccess.Windows;

public sealed record WakeOnLanRelaySendResult(bool Sent, int PacketsSent, string? Error);

/// <summary>
/// Local Wake-on-LAN relay used by an online Host Agent on the same LAN as a sleeping target.
/// The backend sends an authenticated relay request over SignalR; this class broadcasts the
/// magic packet on the relay machine's local network.
/// </summary>
public static class WakeOnLanRelay
{
    private static readonly int[] Ports = [9, 7];

    public static async Task<WakeOnLanRelaySendResult> SendAsync(
        string macAddress,
        string? targetPrivateIp,
        CancellationToken cancellationToken = default)
    {
        var mac = WakeOnLanPacket.TryParseMac(macAddress);
        if (mac is null)
            return new WakeOnLanRelaySendResult(false, 0, "The target MAC address is invalid.");

        var packet = WakeOnLanPacket.BuildMagicPacket(mac);
        var targets = WakeOnLanPacket.GetBroadcastTargets(targetPrivateIp);
        var sent = 0;
        string? lastError = null;

        try
        {
            using var udp = new UdpClient { EnableBroadcast = true };
            foreach (var target in targets)
            {
                foreach (var port in Ports)
                {
                    try
                    {
                        await udp.SendAsync(packet, new IPEndPoint(target, port), cancellationToken)
                            .ConfigureAwait(false);
                        sent++;
                    }
                    catch (Exception ex) when (ex is SocketException or IOException)
                    {
                        lastError = ex.Message;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            lastError = ex.Message;
        }

        return sent > 0
            ? new WakeOnLanRelaySendResult(true, sent, null)
            : new WakeOnLanRelaySendResult(false, 0, lastError ?? "No wake packet could be broadcast.");
    }
}
