using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Silent camera snapshot capture (no UI, no preview window).
/// Uses the default camera through WinRT MediaCapture and uploads a JPEG to the control plane.
/// </summary>
public sealed class CameraCapture
{
    private readonly HttpClient _http;
    private readonly Func<Guid?> _deviceId;
    private readonly Func<string?> _accessToken;
    private readonly AgentLogger _log;

    /// <summary>Camera hardware is exclusive across snapshots and clips; share one lock.</summary>
    internal static readonly SemaphoreSlim CameraLock = new(1, 1);

    public CameraCapture(HttpClient http, Func<Guid?> deviceId, Func<string?> accessToken, AgentLogger log)
    {
        _http = http;
        _deviceId = deviceId;
        _accessToken = accessToken;
        _log = log;
    }

    /// <summary>Captures one JPEG frame from the shared Host camera (used by snapshot and live camera).</summary>
    public async Task<byte[]?> CaptureJpegBytesAsync()
    {
        // Privacy Mode must keep the physical camera/LED off; a snapshot request while
        // it is active returns no frame instead of waking the camera.
        if (LeoAccess.Media.Windows.ScreenCapturePrivacy.IsPrivacyScreenActive)
            return null;

        await CameraLock.WaitAsync();
        MediaCapture? capture = null;
        try
        {
            capture = new MediaCapture();
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Video,
                PhotoCaptureSource = PhotoCaptureSource.VideoPreview
            });

            using var stream = new InMemoryRandomAccessStream();
            await capture.CapturePhotoToStreamAsync(ImageEncodingProperties.CreateJpeg(), stream);
            stream.Seek(0);

            var bytes = new byte[stream.Size];
            using (var reader = new DataReader(stream))
            {
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(bytes);
            }

            if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
            {
                _log.Warn("Camera snapshot did not produce a valid JPEG.");
                return null;
            }

            return bytes;
        }
        catch (Exception ex)
        {
            _log.Warn($"Camera capture failed: {ex.Message}");
            return null;
        }
        finally
        {
            capture?.Dispose();
            CameraLock.Release();
        }
    }

    public async Task CaptureAndUploadAsync()
    {
        try
        {
            var deviceId = _deviceId();
            if (deviceId is null || string.IsNullOrWhiteSpace(_accessToken()))
                return;

            var bytes = await CaptureJpegBytesAsync();
            if (bytes is null)
                return;

            await UploadJpegAsync(bytes);
        }
        catch (Exception ex)
        {
            _log.Warn($"Camera snapshot failed: {ex.Message}");
        }
    }

    /// <summary>Uploads an already captured JPEG (for example from the live camera reader).</summary>
    public async Task UploadJpegAsync(byte[] bytes)
    {
        try
        {
            var deviceId = _deviceId();
            var token = _accessToken();
            if (deviceId is null || string.IsNullOrWhiteSpace(token) || bytes.Length == 0)
                return;

            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/devices/{deviceId}/camera/snapshot")
            {
                Content = JsonContent.Create(new LeoAccess.Contracts.Devices.CameraSnapshotUploadDto(
                    Convert.ToBase64String(bytes),
                    DateTimeOffset.UtcNow))
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _http.SendAsync(request);
            if (response.IsSuccessStatusCode)
                _log.Info($"Camera snapshot uploaded ({bytes.Length} bytes).");
            else
                _log.Warn($"Camera snapshot upload returned HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            _log.Warn($"Camera snapshot upload failed: {ex.Message}");
        }
    }
}
