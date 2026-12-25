using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Silent on-demand camera clip recording (H.264 MP4, no UI) uploaded to the control plane.
/// </summary>
public sealed class CameraRecorder
{
    private readonly HttpClient _http;
    private readonly Func<Guid?> _deviceId;
    private readonly Func<string?> _accessToken;
    private readonly AgentLogger _log;

    public CameraRecorder(HttpClient http, Func<Guid?> deviceId, Func<string?> accessToken, AgentLogger log)
    {
        _http = http;
        _deviceId = deviceId;
        _accessToken = accessToken;
        _log = log;
    }

    public async Task RecordAndUploadAsync(int seconds)
    {
        // Do not wake the camera/LED while total Host stealth (Privacy Mode) is active.
        if (LeoAccess.Media.Windows.ScreenCapturePrivacy.IsPrivacyScreenActive)
        {
            _log.Info("Camera clip skipped while Host Privacy Mode is active.");
            return;
        }

        await CameraCapture.CameraLock.WaitAsync();
        MediaCapture? capture = null;
        try
        {
            var deviceId = _deviceId();
            var token = _accessToken();
            if (deviceId is null || string.IsNullOrWhiteSpace(token))
                return;

            seconds = Math.Clamp(seconds, 3, 60);
            capture = new MediaCapture();
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Video,
                PhotoCaptureSource = PhotoCaptureSource.VideoPreview
            });

            using var stream = new InMemoryRandomAccessStream();
            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD720p);
            await capture.StartRecordToStreamAsync(profile, stream);
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            await capture.StopRecordAsync();
            stream.Seek(0);

            var bytes = new byte[stream.Size];
            using (var reader = new DataReader(stream))
            {
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(bytes);
            }

            if (bytes.Length < 32)
            {
                _log.Warn("Camera recording produced an empty stream.");
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/devices/{deviceId}/camera/video")
            {
                Content = JsonContent.Create(new LeoAccess.Contracts.Devices.CameraVideoUploadDto(
                    Convert.ToBase64String(bytes),
                    DateTimeOffset.UtcNow,
                    seconds))
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _http.SendAsync(request);
            if (response.IsSuccessStatusCode)
                _log.Info($"Camera clip uploaded ({seconds}s, {bytes.Length} bytes).");
            else
                _log.Warn($"Camera clip upload returned HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            _log.Warn($"Camera recording failed: {ex.Message}");
        }
        finally
        {
            capture?.Dispose();
            CameraCapture.CameraLock.Release();
        }
    }
}
