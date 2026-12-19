using LeoAccess.Media.WebRtc;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class WebRtcSdpFingerprintTests
{
    [Fact]
    public void ExtractSha256_NormalisesFingerprint()
    {
        const string sdp = """
            v=0
            o=- 1 1 IN IP4 127.0.0.1
            s=-
            t=0 0
            m=video 9 UDP/TLS/RTP/SAVPF 96
            a=fingerprint:sha-256 AB:CD:EF:01:23:45:67:89
            a=setup:actpass
            """;

        Assert.Equal("AB:CD:EF:01:23:45:67:89", WebRtcSdpFingerprint.ExtractSha256(sdp));
        Assert.Null(WebRtcSdpFingerprint.ExtractSha256("v=0\nm=video 9 UDP/TLS/RTP/SAVPF 96"));
    }

    [Fact]
    public void RequiresRecreation_OnlyWhenBothFingerprintsDiffer()
    {
        Assert.True(WebRtcSdpFingerprint.RequiresRecreation("AA:BB", "CC:DD"));
        Assert.False(WebRtcSdpFingerprint.RequiresRecreation("AA:BB", "aa:bb"));
        Assert.False(WebRtcSdpFingerprint.RequiresRecreation(null, "CC:DD"));
        Assert.False(WebRtcSdpFingerprint.RequiresRecreation("AA:BB", null));
    }
}
