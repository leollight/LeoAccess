using LeoAccess.Contracts.Input;
using LeoAccess.Controller.Services;
using LeoAccess.Media.Audio;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class AudioPlaybackSinkTests
{
    private sealed class FakePlaybackSink : IAudioPlaybackSink
    {
        private readonly bool _supported;
        private readonly Exception? _initializeError;
        public int SubmitCount { get; private set; }

        public FakePlaybackSink(bool supported, Exception? initializeError = null)
        {
            _supported = supported;
            _initializeError = initializeError;
        }

        public bool IsSupported() => _supported;

        public Task InitializeAsync(int sampleRate, int channels, CancellationToken cancellationToken)
        {
            if (_initializeError is not null)
                throw _initializeError;
            return Task.CompletedTask;
        }

        public void SubmitPcm16(ReadOnlySpan<short> pcm16Samples) => SubmitCount++;

        public AudioDiagnostics GetDiagnostics() => new(
            true, true, AudioCaptureSourceKind.SystemPlaybackLoopback, "Opus", 48_000, 1,
            0, 0, 0, 0, "Playing", null);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void RecordingSink_DoesNotClaimPlaybackSupport_WhenUnderlyingSinkIsUnavailable()
    {
        var sink = new RecordingAudioPlaybackSink(new FakePlaybackSink(supported: false));
        Assert.False(sink.IsSupported());
    }

    [Fact]
    public async Task RecordingSink_SurfacesInitializationFailure_InsteadOfSilentlyPlayingNothing()
    {
        var sink = new RecordingAudioPlaybackSink(new FakePlaybackSink(supported: true, new InvalidOperationException("device busy")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sink.InitializeAsync(48_000, 1, CancellationToken.None));
        Assert.Contains("PlaybackUnavailable", sink.PlaybackStatus);
    }

    [Fact]
    public async Task RecordingSink_SubmitsPcm_WhenBackendInitializes()
    {
        var backend = new FakePlaybackSink(supported: true);
        var sink = new RecordingAudioPlaybackSink(backend);
        await sink.InitializeAsync(48_000, 1, CancellationToken.None);
        sink.SubmitPcm16(new short[960]);
        Assert.Equal(1, backend.SubmitCount);
    }
}
