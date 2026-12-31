using System.Text.Json;
using LeoAccess.Host.Agent;
using LeoAccess.Media.Audio;
using LeoAccess.Media.Windows;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

[Collection("AgentConfigStore")]
public sealed class Release11638Tests
{
    [Fact]
    public void HelperPrune_KeepsActiveAndOnePreviousVersion()
    {
        var root = Path.Combine(Path.GetTempPath(), "leo-helper-prune-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var name in new[] { "1.3.100", "1.3.101", "1.3.102", "1.3.102.old-20261231" })
                Directory.CreateDirectory(Path.Combine(root, name));
            var previous = Path.Combine(root, "1.3.102.old-20261231");

            var prune = AgentInstaller.SelectHelperDirectoriesToPrune(root, "1.3.102", previous);

            Assert.Equal(2, prune.Count);
            Assert.Contains(Path.Combine(root, "1.3.100"), prune);
            Assert.Contains(Path.Combine(root, "1.3.101"), prune);
            Assert.DoesNotContain(previous, prune);
            Assert.DoesNotContain(Path.Combine(root, "1.3.102"), prune);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HelperPrune_KeepsNewestPreviousWhenNoBackupWasTaken()
    {
        var root = Path.Combine(Path.GetTempPath(), "leo-helper-prune-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var name in new[] { "1.3.100", "1.3.101", "1.3.102" })
                Directory.CreateDirectory(Path.Combine(root, name));
            Directory.SetLastWriteTimeUtc(Path.Combine(root, "1.3.100"), DateTime.UtcNow.AddHours(-2));
            Directory.SetLastWriteTimeUtc(Path.Combine(root, "1.3.101"), DateTime.UtcNow);

            var prune = AgentInstaller.SelectHelperDirectoriesToPrune(root, "1.3.102", null);

            var pruned = Assert.Single(prune);
            Assert.Equal(Path.Combine(root, "1.3.100"), pruned);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HelperServiceAction_SelectsCreateOnFreshMachine_AndConfigureOnUpgrade()
    {
        Assert.Equal(AgentInstaller.HelperServiceAction.Create, AgentInstaller.SelectServiceAction(serviceExists: false));
        Assert.Equal(AgentInstaller.HelperServiceAction.Configure, AgentInstaller.SelectServiceAction(serviceExists: true));
    }

    [Fact]
    public async Task ConfigStore_ConcurrentUpdates_RemainValidJson()
    {
        var root = Path.Combine(Path.GetTempPath(), "leo-config-lock-" + Guid.NewGuid().ToString("N"));
        var previous = Environment.GetEnvironmentVariable("LEOACCESS_AGENT_ROOT");
        Environment.SetEnvironmentVariable("LEOACCESS_AGENT_ROOT", root);
        try
        {
            var store = new AgentConfigStore();
            store.EnsureDirectories();
            await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() =>
                store.Update(c => c.DeviceDisplayName = "HOST-" + i))));

            var config = store.Load();
            Assert.StartsWith("HOST-", config.DeviceDisplayName);
            var json = await File.ReadAllTextAsync(store.ConfigPath);
            using var _ = JsonDocument.Parse(json);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LEOACCESS_AGENT_ROOT", previous);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task IdentityWrites_AreAtomicUnderConcurrency()
    {
        var root = Path.Combine(Path.GetTempPath(), "leo-identity-lock-" + Guid.NewGuid().ToString("N"));
        var previous = Environment.GetEnvironmentVariable("LEOACCESS_AGENT_ROOT");
        Environment.SetEnvironmentVariable("LEOACCESS_AGENT_ROOT", root);
        try
        {
            var store = new AgentConfigStore();
            store.EnsureDirectories();
            var first = Enumerable.Repeat((byte)0x41, 4096).ToArray();
            var second = Enumerable.Repeat((byte)0x42, 4096).ToArray();
            store.WriteIdentity(first);

            var writes = Enumerable.Range(0, 20)
                .Select(i => Task.Run(() => store.WriteIdentity((i % 2 == 0 ? second : first))))
                .ToArray();
            var reads = Enumerable.Range(0, 20)
                .Select(_ => Task.Run(() => AgentConfigStore.ReadIdentityFile(store.IdentityPath)))
                .ToArray();
            await Task.WhenAll(writes.Concat(reads));

            var final = AgentConfigStore.ReadIdentityFile(store.IdentityPath);
            Assert.True(final.SequenceEqual(first) || final.SequenceEqual(second));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LEOACCESS_AGENT_ROOT", previous);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PcmRingBuffer_PreservesContinuityAcrossWrapAround()
    {
        var accumulator = new Pcm16FrameAccumulator();
        const int frameSamples = 960;
        var expected = new List<short>();
        var actual = new List<short>();
        for (var frame = 0; frame < 1000; frame++)
        {
            var chunk = new short[frameSamples];
            for (var i = 0; i < chunk.Length; i++)
                chunk[i] = (short)((frame * frameSamples + i) % 30000);
            expected.AddRange(chunk);
            accumulator.Write(chunk);
            var output = new short[frameSamples];
            Assert.True(accumulator.TryReadFrame(output));
            actual.AddRange(output);
        }

        Assert.Equal(expected, actual);
        Assert.Equal(0, accumulator.Count);
    }

    [Fact]
    public void PcmSpanOverload_MatchesAllocatingOverload()
    {
        var input = new byte[480 * 2 * 2];
        for (var i = 0; i < 480; i++)
        {
            var sample = (short)(i * 17);
            BitConverter.TryWriteBytes(input.AsSpan(i * 4), sample);
            BitConverter.TryWriteBytes(input.AsSpan(i * 4 + 2), sample);
        }

        var expected = OpusAudioCodecAdapter.DownmixAndResampleToMonoPcm16(input, 48000, 2, 16, false);
        var destination = new short[expected.Length];
        var written = OpusAudioCodecAdapter.DownmixAndResampleToMonoPcm16(
            input, 48000, 2, 16, false, destination);

        Assert.Equal(expected.Length, written);
        Assert.Equal(expected, destination);
    }
}

[CollectionDefinition("AgentConfigStore", DisableParallelization = true)]
public sealed class AgentConfigStoreCollection;
