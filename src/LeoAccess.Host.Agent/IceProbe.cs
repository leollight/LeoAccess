using System.IO;
using System.Text;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Standalone ICE gathering probe used to diagnose Host-side STUN/TURN reaching.
/// Writes gathered candidate lines and candidate errors to a result file.
/// </summary>
internal static class IceProbe
{
    public static int Run(string resultPath, string? stunUrl = null)
    {
        var log = new StringBuilder();
        try
        {
            stunUrl = string.IsNullOrWhiteSpace(stunUrl)
                ? Environment.GetEnvironmentVariable("LEOACCESS_STUN_URL")
                : stunUrl;
            if (string.IsNullOrWhiteSpace(stunUrl))
                stunUrl = "stun:turn.example.com:3478";
            if (!Uri.TryCreate(stunUrl, UriKind.Absolute, out var stunUri)
                || stunUri.Scheme is not ("stun" or "stuns")
                || string.IsNullOrWhiteSpace(stunUri.Host))
            {
                throw new InvalidOperationException(
                    "ICE test requires a valid stun:/stuns: URL (argument or LEOACCESS_STUN_URL).");
            }

            var config = new RTCConfiguration
            {
                iceServers =
                [
                    new RTCIceServer { urls = stunUrl }
                ],
                iceTransportPolicy = RTCIceTransportPolicy.all
            };

            using var peer = new RTCPeerConnection(config);
            peer.onicecandidate += candidate =>
                log.AppendLine("candidate " + (candidate?.candidate ?? "none"));
            peer.onicecandidateerror += (candidate, error) =>
                log.AppendLine("candidate-error " + error + " " + (candidate?.candidate ?? "none"));
            peer.onicegatheringstatechange += state =>
                log.AppendLine("gathering " + state);
            peer.oniceconnectionstatechange += state =>
                log.AppendLine("ice-state " + state);

            var formats = new List<VideoFormat>
            {
                new(VideoCodecsEnum.VP8, 96, VideoFormat.DEFAULT_CLOCK_RATE, string.Empty)
            };
            peer.addTrack(new MediaStreamTrack(formats, MediaStreamStatusEnum.SendOnly));

            var offer = peer.createOffer(new RTCOfferOptions());
            if (offer is not null && !string.IsNullOrWhiteSpace(offer.sdp))
                peer.setLocalDescription(offer).GetAwaiter().GetResult();

            Thread.Sleep(TimeSpan.FromSeconds(12));
            log.AppendLine("local-sdp-has-candidates=" +
                           (peer.localDescription?.sdp?.ToString()
                               .Contains("a=candidate", StringComparison.Ordinal) ?? false));
            File.WriteAllText(resultPath, log.ToString());
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                File.WriteAllText(resultPath, "error " + ex);
            }
            catch
            {
                // Best effort.
            }
            return 1;
        }
    }
}
