using System.Net;
using LeoAccess.Contracts.Devices;
using Xunit;

namespace LeoAccess.Contracts.Tests;

public sealed class WakeOnLanPacketTests
{
    [Theory]
    [InlineData("AA-BB-CC-DD-EE-FF")]
    [InlineData("aa:bb:cc:dd:ee:ff")]
    [InlineData("AABB.CCDD.EEFF")]
    public void TryParseMac_AcceptsCommonFormats(string value)
    {
        var mac = WakeOnLanPacket.TryParseMac(value);
        Assert.NotNull(mac);
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF }, mac);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AA-BB-CC-DD-EE")]
    [InlineData("AA-BB-CC-DD-EE-FF-00")]
    [InlineData("GG-BB-CC-DD-EE-FF")]
    [InlineData("00-00-00-00-00-00")]
    [InlineData("01-BB-CC-DD-EE-FF")]
    public void TryParseMac_RejectsInvalidOrNonUnicastValues(string? value)
    {
        Assert.Null(WakeOnLanPacket.TryParseMac(value));
    }

    [Fact]
    public void BuildMagicPacket_ContainsSixFFAndSixteenMacCopies()
    {
        var mac = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF };
        var packet = WakeOnLanPacket.BuildMagicPacket(mac);

        Assert.Equal(WakeOnLanPacket.PayloadLength, packet.Length);
        Assert.Equal(6 + 16 * 6, packet.Length);
        Assert.All(packet.Take(6), b => Assert.Equal(0xFF, b));
        for (var repeat = 0; repeat < 16; repeat++)
        {
            Assert.Equal(mac, packet.Skip(6 + repeat * 6).Take(6).ToArray());
        }
    }

    [Fact]
    public void GetBroadcastTargets_UsesGlobalAndPrivateSlash24Broadcast()
    {
        var targets = WakeOnLanPacket.GetBroadcastTargets("192.168.1.50");
        Assert.Contains(IPAddress.Broadcast, targets);
        Assert.Contains(IPAddress.Parse("192.168.1.255"), targets);
        Assert.DoesNotContain(IPAddress.Parse("192.168.1.50"), targets);
    }

    [Fact]
    public void GetBroadcastTargets_DoesNotBroadcastPublicOrInvalidAddresses()
    {
        Assert.Equal(new[] { IPAddress.Broadcast }, WakeOnLanPacket.GetBroadcastTargets("8.8.8.8"));
        Assert.Equal(new[] { IPAddress.Broadcast }, WakeOnLanPacket.GetBroadcastTargets("not-an-ip"));
        Assert.Equal(new[] { IPAddress.Broadcast }, WakeOnLanPacket.GetBroadcastTargets(null));
    }

    [Fact]
    public void IsPrivateIPv4_RecognizesRfc1918RangesOnly()
    {
        Assert.True(WakeOnLanPacket.IsPrivateIPv4(IPAddress.Parse("10.1.2.3")));
        Assert.True(WakeOnLanPacket.IsPrivateIPv4(IPAddress.Parse("172.16.0.1")));
        Assert.True(WakeOnLanPacket.IsPrivateIPv4(IPAddress.Parse("172.31.255.254")));
        Assert.True(WakeOnLanPacket.IsPrivateIPv4(IPAddress.Parse("192.168.0.1")));
        Assert.False(WakeOnLanPacket.IsPrivateIPv4(IPAddress.Parse("172.32.0.1")));
        Assert.False(WakeOnLanPacket.IsPrivateIPv4(IPAddress.Parse("8.8.8.8")));
    }
}
