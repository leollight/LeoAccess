using LeoAccess.Backend.Services;
using Microsoft.Extensions.Configuration;
using Xunit;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace LeoAccess.Backend.Tests;

public sealed class StorageDashboardTests
{
    [Fact]
    public async Task Dashboard_ReportsCategoriesAndPersistsHistory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leoaccess-storage-{Guid.NewGuid():N}");
        var backups = Path.Combine(root, "App_Data", "Backups");
        var temp = Path.Combine(root, "temp");
        var historyPath = Path.Combine(root, "App_Data", "storage-history.json");
        Directory.CreateDirectory(backups);
        Directory.CreateDirectory(temp);

        try
        {
            await File.WriteAllBytesAsync(Path.Combine(backups, "rollback.dump.enc"), new byte[4096]);
            await File.WriteAllBytesAsync(Path.Combine(temp, "scratch.bin"), new byte[2048]);

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:HistoryFilePath"] = historyPath,
                    ["Storage:BackupDirectories:0"] = backups,
                    ["Storage:TempDirectories:0"] = temp,
                    ["Storage:ApplicationDirectories:0"] = root
                })
                .Build();

            var environment = new TestHostEnvironment(root);
            var service = new StorageStatusService(environment, configuration);

            var dashboard = await service.GetDashboardAsync(forceRefresh: true);

            Assert.True(dashboard.TotalBytes > 0);
            Assert.True(dashboard.UsedBytes > 0);
            Assert.True(dashboard.AvailableBytes >= 0);
            Assert.InRange(dashboard.UsedPercent, 0, 100);
            Assert.Equal(6, dashboard.Categories.Count);
            Assert.Contains(dashboard.Categories, category =>
                category.Key == "backup" && category.SizeBytes >= 4096);
            Assert.Contains(dashboard.Categories, category =>
                category.Key == "temporary" && category.SizeBytes >= 2048);
            Assert.Contains(dashboard.Categories, category =>
                category.Key == "previous" && category.SizeBytes >= 0);
            Assert.Contains(dashboard.Categories, category =>
                category.Key == "system" && category.SizeBytes >= 0);
            Assert.NotEmpty(dashboard.History);
            Assert.True(File.Exists(historyPath));

            var second = await service.GetDashboardAsync(forceRefresh: false);
            Assert.NotEmpty(second.History);
            Assert.Equal(dashboard.VolumeRoot, second.VolumeRoot);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(49, "ok")]
    [InlineData(50, "warning")]
    [InlineData(51, "warning")]
    [InlineData(70, "warning")]
    [InlineData(80, "warning")]
    [InlineData(90, "critical")]
    public void StorageStatus_WarnsAboveFiftyPercentUsed(double usedPercent, string expected)
    {
        Assert.Equal(expected, StorageStatusService.EvaluateStatus(usedPercent, 50, 90));
    }

    [Fact]
    public async Task Cleanup_RemovesOnlyStaleApplicationTemporaryFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leoaccess-cleanup-{Guid.NewGuid():N}");
        var appTemp = Path.Combine(root, "App_Data", "Temp");
        var configuredTemp = Path.Combine(root, "scratch");
        Directory.CreateDirectory(appTemp);
        Directory.CreateDirectory(configuredTemp);

        try
        {
            var staleAppFile = Path.Combine(appTemp, "stale-upload.bin");
            var activeAppFile = Path.Combine(appTemp, "active-upload.bin");
            var staleConfiguredFile = Path.Combine(configuredTemp, "stale-scratch.bin");
            await File.WriteAllBytesAsync(staleAppFile, new byte[1024]);
            await File.WriteAllBytesAsync(activeAppFile, new byte[2048]);
            await File.WriteAllBytesAsync(staleConfiguredFile, new byte[512]);
            File.SetLastWriteTimeUtc(staleAppFile, DateTime.UtcNow.AddHours(-3));
            File.SetLastWriteTimeUtc(staleConfiguredFile, DateTime.UtcNow.AddHours(-2));

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:CleanupDirectories:0"] = configuredTemp
                })
                .Build();

            var service = new StorageStatusService(new TestHostEnvironment(root), configuration);
            var removed = await service.CleanTemporaryFilesAsync();

            Assert.True(removed >= 1536);
            Assert.False(File.Exists(staleAppFile));
            Assert.False(File.Exists(staleConfiguredFile));
            Assert.True(File.Exists(activeAppFile));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ClearStorage_RemovesStaleTreesAndBackups_ButKeepsLiveApplicationAndNewestBackup()
    {
        var parent = Path.Combine(Path.GetTempPath(), $"leoaccess-clear-{Guid.NewGuid():N}");
        var root = Path.Combine(parent, "app");
        var oldApp = Path.Combine(parent, "app-pre-11161-20261225T000000Z");
        var backups = Path.Combine(parent, "backups");
        var appData = Path.Combine(root, "App_Data");
        var temp = Path.Combine(appData, "Temp");
        var hostInstaller = Path.Combine(appData, "HostInstaller");
        var archives = Path.Combine(hostInstaller, "agent-archives");
        var oldBak = Path.Combine(hostInstaller, "HostInstaller.bak-11161-20261225T000000Z");
        var siblingBak = Path.Combine(appData, "HostInstaller.bak-1337-20261225T000000Z");
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(archives);
        Directory.CreateDirectory(oldBak);
        Directory.CreateDirectory(siblingBak);
        Directory.CreateDirectory(oldApp);
        Directory.CreateDirectory(backups);
        Directory.CreateDirectory(root);

        try
        {
            var liveDll = Path.Combine(root, "LeoAccess.Backend.dll");
            await File.WriteAllBytesAsync(liveDll, new byte[256]);
            var staleTemp = Path.Combine(temp, "stale.bin");
            await File.WriteAllBytesAsync(staleTemp, new byte[128]);
            File.SetLastWriteTimeUtc(staleTemp, DateTime.UtcNow.AddHours(-2));

            var currentHash = "currentagenthash";
            await File.WriteAllTextAsync(
                Path.Combine(hostInstaller, "host-agent-manifest.json"),
                $"{{\"sha256\":\"{currentHash}\"}}");
            var currentArchive = Path.Combine(archives, $"LeoAccess.Host.Agent-{currentHash}.zip");
            var oldArchive = Path.Combine(archives, "LeoAccess.Host.Agent-oldhash.zip");
            await File.WriteAllBytesAsync(currentArchive, new byte[64]);
            await File.WriteAllBytesAsync(oldArchive, new byte[64]);
            await File.WriteAllBytesAsync(Path.Combine(oldBak, "old.bin"), new byte[64]);
            await File.WriteAllBytesAsync(Path.Combine(siblingBak, "old.bin"), new byte[64]);
            await File.WriteAllBytesAsync(Path.Combine(oldApp, "old.dll"), new byte[64]);
            // Deliberately fresh mtime: the folder-name timestamp must still trigger deletion.
            Directory.SetLastWriteTimeUtc(oldApp, DateTime.UtcNow);

            var oldDump = Path.Combine(backups, "leoaccess_prod-old.dump");
            var newDump = Path.Combine(backups, "leoaccess_prod-new.dump");
            await File.WriteAllBytesAsync(oldDump, new byte[512]);
            await File.WriteAllBytesAsync(newDump, new byte[1024]);
            await File.WriteAllTextAsync(oldDump + ".sha256", "old");
            await File.WriteAllTextAsync(newDump + ".sha256", "new");
            File.SetLastWriteTimeUtc(oldDump, DateTime.UtcNow.AddDays(-2));

            var oldRollback = Path.Combine(backups, "controller-packages-pre-old.tar.gz");
            var newRollback = Path.Combine(backups, "app-bin-pre-new.tar.gz");
            await File.WriteAllBytesAsync(oldRollback, new byte[512]);
            await File.WriteAllBytesAsync(newRollback, new byte[512]);
            File.SetLastWriteTimeUtc(oldRollback, DateTime.UtcNow.AddHours(-2));

            var postgresBackups = Path.Combine(backups, "postgres");
            Directory.CreateDirectory(postgresBackups);
            var oldEncrypted = Path.Combine(postgresBackups, "leoaccess_prod-old.dump.enc");
            var newEncrypted = Path.Combine(postgresBackups, "leoaccess_prod-new.dump.enc");
            await File.WriteAllBytesAsync(oldEncrypted, new byte[256]);
            await File.WriteAllBytesAsync(newEncrypted, new byte[256]);
            await File.WriteAllTextAsync(oldEncrypted + ".sha256", "old");
            await File.WriteAllTextAsync(newEncrypted + ".sha256", "new");
            File.SetLastWriteTimeUtc(oldEncrypted, DateTime.UtcNow.AddDays(-2));

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:BackupDirectories:0"] = backups
                })
                .Build();

            var service = new StorageStatusService(new TestHostEnvironment(root), configuration);
            var result = await service.ClearStorageAsync(
                includeTemporaryFiles: true,
                includeOldPackages: true,
                includePreviousBackups: true);

            Assert.True(result.RemovedBytes > 0);
            Assert.True(File.Exists(liveDll), "The live application must be preserved.");
            Assert.False(File.Exists(staleTemp), "Stale temporary files must be removed.");
            Assert.False(Directory.Exists(oldBak), "Obsolete package backups must be removed.");
            Assert.False(Directory.Exists(siblingBak), "Sibling deployment backup trees must be removed.");
            Assert.False(Directory.Exists(oldApp), "Old application trees must be removed.");
            Assert.False(File.Exists(oldArchive), "Obsolete Agent archives must be removed.");
            Assert.True(File.Exists(currentArchive), "The current Agent archive must be preserved.");
            Assert.False(File.Exists(oldDump), "Historical database dumps must be removed.");
            Assert.False(File.Exists(oldDump + ".sha256"), "Historical dump checksums must be removed.");
            Assert.True(File.Exists(newDump), "The newest database dump must be preserved.");
            Assert.True(File.Exists(newDump + ".sha256"), "The newest dump checksum must be preserved.");
            Assert.False(File.Exists(oldRollback), "Old deployment rollback tarballs must be removed.");
            Assert.True(File.Exists(newRollback), "A recently created rollback tarball must be preserved.");
            Assert.False(File.Exists(oldEncrypted), "Older encrypted backups must be removed.");
            Assert.True(File.Exists(newEncrypted), "The newest encrypted backup must be preserved.");
        }
        finally
        {
            try { Directory.Delete(parent, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ClearStorage_DeletesOlderPackageBackups_AndKeepsNewest()
    {
        var parent = Path.Combine(Path.GetTempPath(), $"leoaccess-packages-{Guid.NewGuid():N}");
        var root = Path.Combine(parent, "app");
        var backups = Path.Combine(parent, "backups");
        var oldPackage = Path.Combine(backups, "packages-1.1.16.33-20261229T000000Z");
        var newPackage = Path.Combine(backups, "packages-1.1.16.34-20261230T000000Z");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(oldPackage);
        Directory.CreateDirectory(newPackage);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(oldPackage, "old.tar.gz"), new byte[4096]);
            await File.WriteAllBytesAsync(Path.Combine(newPackage, "new.tar.gz"), new byte[2048]);
            Directory.SetLastWriteTimeUtc(oldPackage, DateTime.UtcNow.AddHours(-2));
            Directory.SetLastWriteTimeUtc(newPackage, DateTime.UtcNow.AddHours(-1));

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:BackupDirectories:0"] = backups
                })
                .Build();
            var service = new StorageStatusService(new TestHostEnvironment(root), configuration);

            var result = await service.ClearStorageAsync(
                includeTemporaryFiles: false,
                includeOldPackages: false,
                includePreviousBackups: true);

            Assert.False(Directory.Exists(oldPackage), "Older package backups must be removed.");
            Assert.True(Directory.Exists(newPackage), "The newest package backup must be preserved.");
            Assert.True(result.RemovedBytes >= 4096, "Actual freed bytes must be reported.");
            Assert.Contains(result.Details, detail => detail.Contains("previous backups", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(parent, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ClearStorage_ReportsPermissionFailure_InsteadOfCountingUndeletedBytes()
    {
        var parent = Path.Combine(Path.GetTempPath(), $"leoaccess-locked-{Guid.NewGuid():N}");
        var root = Path.Combine(parent, "app");
        var oldApp = Path.Combine(parent, "app-pre-11160-20261225T000000Z");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(oldApp);
        var lockedFile = Path.Combine(oldApp, "locked.bin");
        try
        {
            await File.WriteAllBytesAsync(lockedFile, new byte[8192]);
            Directory.SetLastWriteTimeUtc(oldApp, DateTime.UtcNow.AddHours(-2));

            var configuration = new ConfigurationBuilder().Build();
            var service = new StorageStatusService(new TestHostEnvironment(root), configuration);

            using var handle = new FileStream(
                lockedFile,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);
            var result = await service.ClearStorageAsync(
                includeTemporaryFiles: false,
                includeOldPackages: false,
                includePreviousBackups: true);

            Assert.True(Directory.Exists(oldApp), "A locked tree must remain on disk.");
            Assert.Contains(result.Details, detail =>
                detail.Contains("require privileged cleanup", StringComparison.OrdinalIgnoreCase));
            Assert.True(result.RemovedBytes < 8192, "Undeleted bytes must not be counted as freed.");
        }
        finally
        {
            try { Directory.Delete(parent, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ClearStorage_SelectsNewestPackageByTimestampName_NotMutableMtime()
    {
        var parent = Path.Combine(Path.GetTempPath(), $"leoaccess-package-order-{Guid.NewGuid():N}");
        var root = Path.Combine(parent, "app");
        var backups = Path.Combine(parent, "backups");
        var olderByName = Path.Combine(backups, "packages-1.1.16.10-20261225T000000Z");
        var newerByName = Path.Combine(backups, "packages-1.1.16.20-20261226T000000Z");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(olderByName);
        Directory.CreateDirectory(newerByName);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(olderByName, "old.bin"), new byte[1024]);
            await File.WriteAllBytesAsync(Path.Combine(newerByName, "new.bin"), new byte[1024]);
            // Deliberately invert mtimes: the older timestamp must still win by name.
            Directory.SetLastWriteTimeUtc(olderByName, DateTime.UtcNow);
            Directory.SetLastWriteTimeUtc(newerByName, DateTime.UtcNow.AddDays(-2));

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:BackupDirectories:0"] = backups
                })
                .Build();
            var service = new StorageStatusService(new TestHostEnvironment(root), configuration);

            await service.ClearStorageAsync(
                includeTemporaryFiles: false,
                includeOldPackages: false,
                includePreviousBackups: true);

            Assert.False(Directory.Exists(olderByName), "The older timestamped package must be removed.");
            Assert.True(Directory.Exists(newerByName), "The newest timestamped package must be preserved.");
        }
        finally
        {
            try { Directory.Delete(parent, recursive: true); } catch { }
        }
    }

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "LeoAccess.Backend.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
