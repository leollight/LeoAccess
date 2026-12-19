using System.Text.RegularExpressions;

namespace LeoAccess.Media.WebRtc;

/// <summary>
/// Extracts the SHA-256 DTLS fingerprint from an SDP offer. A changed fingerprint means the
/// Controller restarted its peer connection, so the Host must recreate the media session rather
/// than applying the offer to the old DTLS transport.
/// </summary>
public static partial class WebRtcSdpFingerprint
{
    [GeneratedRegex(@"a=fingerprint:sha-256\s+([0-9A-Fa-f:]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FingerprintRegex();

    public static string? ExtractSha256(string? sdp)
    {
        if (string.IsNullOrWhiteSpace(sdp))
            return null;

        var match = FingerprintRegex().Match(sdp);
        if (!match.Success)
            return null;

        return match.Groups[1].Value
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .TrimEnd(':')
            .ToUpperInvariant();
    }

    public static bool RequiresRecreation(string? currentFingerprint, string? offerFingerprint) =>
        !string.IsNullOrWhiteSpace(currentFingerprint)
        && !string.IsNullOrWhiteSpace(offerFingerprint)
        && !string.Equals(currentFingerprint, offerFingerprint, StringComparison.OrdinalIgnoreCase);
}
