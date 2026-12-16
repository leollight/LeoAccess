using System.Diagnostics;
using LeoAccess.Controller.Services;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class UpdaterLauncherTests
{
    private static string CopyDummyExecutable(string destination)
    {
        var source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "where.exe");
        Assert.True(File.Exists(source), $"Missing test executable: {source}");
        File.Copy(source, destination, overwrite: true);
        return destination;
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(150);
        }
        Assert.True(condition(), "Updater did not finish within the expected time.");
    }

    [Fact]
    [Trait("Category", "Updater")]
    public async Task ExternalUpdater_ReplacesPayloadWithoutTouchingRunningProcess_AndRestarts()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-updater-{Guid.NewGuid():N}");
        var target = Path.Combine(root, "Target Dir");
        var payload = Path.Combine(root, "Staged Payload");
        var staging = Path.Combine(root, "Staging Root");
        try
        {
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(payload);
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(target, "old-marker.txt"), "old");
            CopyDummyExecutable(Path.Combine(target, "TestApp.exe"));
            File.WriteAllText(Path.Combine(payload, "new-marker.txt"), "new");
            CopyDummyExecutable(Path.Combine(payload, "TestApp.exe"));

            UpdateLauncher.Launch(payload, staging, target, "TestApp.exe", int.MaxValue - 1);

            await WaitForAsync(
                () => !Directory.Exists(staging) && File.Exists(Path.Combine(target, "new-marker.txt")),
                TimeSpan.FromSeconds(30));

            Assert.False(File.Exists(Path.Combine(target, "old-marker.txt")));
            Assert.True(File.Exists(Path.Combine(target, "TestApp.exe")));
            Assert.Empty(Directory.GetDirectories(root, "Target Dir.backup-*"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Updater")]
    public async Task ExternalUpdater_SucceedsEvenWhenCallerCurrentDirectoryIsTargetDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-updater-cwd-{Guid.NewGuid():N}");
        var target = Path.Combine(root, "Target Dir");
        var payload = Path.Combine(root, "Staged Payload");
        var staging = Path.Combine(root, "Staging Root");
        var originalCwd = Environment.CurrentDirectory;
        try
        {
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(payload);
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(target, "old-marker.txt"), "old");
            CopyDummyExecutable(Path.Combine(target, "TestApp.exe"));
            File.WriteAllText(Path.Combine(payload, "new-marker.txt"), "new");
            CopyDummyExecutable(Path.Combine(payload, "TestApp.exe"));

            Environment.CurrentDirectory = target;
            UpdateLauncher.Launch(payload, staging, target, "TestApp.exe", int.MaxValue - 1);
            Environment.CurrentDirectory = originalCwd;

            await WaitForAsync(
                () => !Directory.Exists(staging) && File.Exists(Path.Combine(target, "new-marker.txt")),
                TimeSpan.FromSeconds(30));

            Assert.False(File.Exists(Path.Combine(target, "old-marker.txt")));
            Assert.True(File.Exists(Path.Combine(target, "TestApp.exe")));
            Assert.Empty(Directory.GetDirectories(root, "Target Dir.backup-*"));
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Updater")]
    public async Task ExternalUpdater_RollsBackWhenStagedPayloadIsInvalid()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-updater-rollback-{Guid.NewGuid():N}");
        var target = Path.Combine(root, "Target Dir");
        var payload = Path.Combine(root, "Staged Payload");
        var staging = Path.Combine(root, "Staging Root");
        try
        {
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(payload);
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(target, "old-marker.txt"), "old");
            CopyDummyExecutable(Path.Combine(target, "TestApp.exe"));
            File.WriteAllText(Path.Combine(payload, "broken-marker.txt"), "broken");

            UpdateLauncher.Launch(payload, staging, target, "TestApp.exe", int.MaxValue - 1);

            await WaitForAsync(
                () => !Directory.Exists(staging) && File.Exists(Path.Combine(target, "old-marker.txt")),
                TimeSpan.FromSeconds(30));

            Assert.False(File.Exists(Path.Combine(target, "broken-marker.txt")));
            Assert.True(File.Exists(Path.Combine(target, "TestApp.exe")));
            Assert.Empty(Directory.GetDirectories(root, "Target Dir.backup-*"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
