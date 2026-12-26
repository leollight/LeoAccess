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
    public static int Run(string resultPath)
    {
        var log = new StringBuilder();
        try
        {
            var config = new RTCConfiguration
            {
                iceServers =
                [
                    new RTCIceServer { urls = "stun:132.145.31.227:3478" }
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
