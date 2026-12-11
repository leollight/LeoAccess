using System.IO;
using System.Media;

namespace LeoAccess.Controller.Services;

public enum ControllerSound
{
    PhotoShutter,
    RecordingStart,
    RecordingStop,
    HostConnected,
    ComputerAvailable,
    InputStart,
    InputStop
}

/// <summary>
/// Short, generated notification tones so the Controller has consistent audible feedback without
/// shipping external media files. Sounds are created once, played asynchronously, and never throw
/// into callers (a missing audio device must not break a remote session).
/// </summary>
public static class ControllerSounds
{
    private const int SampleRate = 44_100;
    private static readonly Dictionary<ControllerSound, SoundPlayer> Players = new();
    private static readonly object Sync = new();
    private static bool _initialized;

    public static void Play(ControllerSound sound)
    {
        try
        {
            lock (Sync)
            {
                EnsureInitialized();
                if (Players.TryGetValue(sound, out var player))
                    player.Play();
            }
        }
        catch
        {
            // Audio feedback is best-effort; never fail the action that triggered it.
        }
    }

    private static void EnsureInitialized()
    {
        if (_initialized)
            return;

        Players[ControllerSound.PhotoShutter] = Create(BuildShutter());
        Players[ControllerSound.RecordingStart] = Create(BuildTone([(660, 0.00, 0.10), (990, 0.09, 0.16)]));
        Players[ControllerSound.RecordingStop] = Create(BuildTone([(990, 0.00, 0.10), (660, 0.09, 0.16)]));
        Players[ControllerSound.HostConnected] = Create(BuildTone([(523.25, 0.00, 0.10), (659.25, 0.09, 0.10), (783.99, 0.18, 0.18)]));
        Players[ControllerSound.ComputerAvailable] = Create(BuildTone([(880, 0.00, 0.11), (1174.66, 0.10, 0.17)]));
        Players[ControllerSound.InputStart] = Create(BuildTone([(740, 0.00, 0.06), (1108, 0.05, 0.09)]));
        Players[ControllerSound.InputStop] = Create(BuildTone([(1108, 0.00, 0.06), (740, 0.05, 0.09)]));
        _initialized = true;
    }

    private static SoundPlayer Create(byte[] wav)
    {
        var player = new SoundPlayer(new MemoryStream(wav, writable: false));
        player.Load();
        return player;
    }

    private static byte[] BuildTone(IReadOnlyList<(double Frequency, double Start, double Duration)> notes)
    {
        var length = (int)(SampleRate * (notes.Max(n => n.Start + n.Duration) + 0.05));
        var samples = new short[length];
        foreach (var (frequency, start, duration) in notes)
        {
            var first = (int)(start * SampleRate);
            var count = (int)(duration * SampleRate);
            for (var i = 0; i < count && first + i < samples.Length; i++)
            {
                var t = (double)i / SampleRate;
                var envelope = Math.Min(1.0, i / (SampleRate * 0.008))
                    * Math.Min(1.0, (count - i) / (SampleRate * 0.05));
                var value = Math.Sin(2 * Math.PI * frequency * t) * 0.22 * envelope;
                samples[first + i] = (short)Math.Clamp(samples[first + i] + value * short.MaxValue, short.MinValue, short.MaxValue);
            }
        }
        return WrapWav(samples);
    }

    private static byte[] BuildShutter()
    {
        var length = (int)(SampleRate * 0.11);
        var samples = new short[length];
        var random = new Random(20261211);
        for (var i = 0; i < length; i++)
        {
            var t = (double)i / SampleRate;
            var click = t < 0.015 ? Math.Sin(2 * Math.PI * 1800 * t) * 0.5 : 0;
            var noise = (random.NextDouble() * 2 - 1)
                * (t < 0.04 ? 0.45 : t < 0.075 ? 0.22 : 0.05);
            var envelope = Math.Min(1.0, i / (SampleRate * 0.002)) * Math.Min(1.0, (length - i) / (SampleRate * 0.02));
            samples[i] = (short)Math.Clamp((click + noise) * envelope * short.MaxValue, short.MinValue, short.MaxValue);
        }
        return WrapWav(samples);
    }

    private static byte[] WrapWav(short[] samples)
    {
        using var stream = new MemoryStream(44 + samples.Length * 2);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + samples.Length * 2);
        writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8.ToArray());
        writer.Write(samples.Length * 2);
        foreach (var sample in samples)
            writer.Write(sample);
        writer.Flush();
        return stream.ToArray();
    }
}
