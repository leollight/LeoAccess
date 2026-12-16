using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LeoAccess.Controller.Services;

public sealed record WakeOnLanSendSummary(
    int PacketsSent,
    int AdaptersUsed,
    string? NormalizedMac,
    IReadOnlyList<string> Targets,
    string? DiagnosticNote);

public static class WakeOnLanHelper
{
    public static byte[]? ParseMacAddress(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac))
            return null;

        var trimmed = mac.Trim();
        var compact = trimmed.Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(".", string.Empty, StringComparison.Ordinal);

        if (compact.Length != 12)
            return null;

        var bytes = new byte[6];
        for (var i = 0; i < 6; i++)
        {
            if (!byte.TryParse(compact.AsSpan(i * 2, 2), System.Globalization.NumberStyles.HexNumber, null, out bytes[i]))
                return null;
        }
        return bytes;
    }

    public static string? FormatMacAddress(byte[]? mac) =>
        mac is { Length: 6 }
            ? BitConverter.ToString(mac)
            : null;

    public static byte[] BuildMagicPacket(byte[] mac)
    {
        if (mac is not { Length: 6 })
            throw new ArgumentException("MAC address must be 6 bytes.", nameof(mac));

        var packet = new byte[6 + 16 * 6];
        for (var i = 0; i < 6; i++)
            packet[i] = 0xFF;

        for (var repeat = 0; repeat < 16; repeat++)
            Array.Copy(mac, 0, packet, 6 + repeat * 6, 6);

        return packet;
    }

    public static IPAddress? ComputeDirectedBroadcast(IPAddress ip, IPAddress? mask)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork)
            return null;

        var ipBytes = ip.GetAddressBytes();
        if (mask is not null && mask.AddressFamily == AddressFamily.InterNetwork)
        {
            var maskBytes = mask.GetAddressBytes();
            var broadcast = new byte[4];
            for (var i = 0; i < 4; i++)
                broadcast[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
            return new IPAddress(broadcast);
        }

        return new IPAddress(new[] { ipBytes[0], ipBytes[1], ipBytes[2], (byte)255 });
    }

    public static async Task<WakeOnLanSendSummary> SendLocalLanMagicPacketsAsync(
        string? macAddress,
        string? reportedPrivateIp,
        IEnumerable<IPEndPoint>? extraTargets = null,
        CancellationToken ct = default)
    {
        var macBytes = ParseMacAddress(macAddress);
        if (macBytes is null)
            return new WakeOnLanSendSummary(0, 0, null, Array.Empty<string>(), "Host MAC address is missing or invalid.");

        var packet = BuildMagicPacket(macBytes);
        var formattedMac = FormatMacAddress(macBytes);
        var sentCount = 0;
        var adaptersUsed = 0;
        var sentTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var extraIpTargets = new List<IPAddress>();
        if (IPAddress.TryParse(reportedPrivateIp, out var hostPrivateIp) && hostPrivateIp.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = hostPrivateIp.GetAddressBytes();
            extraIpTargets.Add(new IPAddress(new[] { b[0], b[1], b[2], (byte)255 }));
        }

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                IPInterfaceProperties props;
                try
                {
                    props = nic.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    var targets = new List<IPAddress> { IPAddress.Broadcast };
                    if (ComputeDirectedBroadcast(uni.Address, uni.IPv4Mask) is { } directed)
                        targets.Add(directed);
                    foreach (var extraIp in extraIpTargets)
                        targets.Add(extraIp);

                    var adapterDispatched = false;
                    try
                    {
                        using var udp = new UdpClient(new IPEndPoint(uni.Address, 0)) { EnableBroadcast = true };
                        foreach (var target in targets.Distinct())
                        {
                            foreach (var port in new[] { 9, 7 })
                            {
                                try
                                {
                                    await udp.SendAsync(packet, packet.Length, new IPEndPoint(target, port));
                                    sentCount++;
                                    adapterDispatched = true;
                                    sentTargets.Add($"{target}:{port}");
                                }
                                catch
                                {
                                    // Individual interface/subnet combinations may block broadcast; continue remaining targets.
                                }
                            }
                        }

                        if (extraTargets is not null)
                        {
                            foreach (var ep in extraTargets)
                            {
                                try
                                {
                                    await udp.SendAsync(packet, packet.Length, ep);
                                    sentCount++;
                                    adapterDispatched = true;
                                    sentTargets.Add(ep.ToString());
                                }
                                catch
                                {
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Adapter could not bind UDP socket; try next adapter.
                    }

                    if (adapterDispatched)
                        adaptersUsed++;
                }
            }
        }
        catch (Exception ex)
        {
            return new WakeOnLanSendSummary(sentCount, adaptersUsed, formattedMac, sentTargets.OrderBy(t => t).ToArray(), ex.Message);
        }

        var note = sentCount > 0
            ? $"Dispatched {sentCount} LAN magic packet(s) to {formattedMac} across {adaptersUsed} active IPv4 adapter(s)."
            : "No active local IPv4 network adapters could dispatch a Wake-on-LAN broadcast packet.";
        return new WakeOnLanSendSummary(sentCount, adaptersUsed, formattedMac, sentTargets.OrderBy(t => t).ToArray(), note);
    }
}
