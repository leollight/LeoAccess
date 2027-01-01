using System.IO.Compression;
using LeoAccess.Host.Agent;
using LeoAccess.Host.Installer;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

[CollectionDefinition("HostUninstallComplete", DisableParallelization = true)]
public sealed class HostUninstallCompleteCollection
{
}

[Collection("HostUninstallComplete")]
public sealed class HostUninstallCompleteTests
{
    [Fact]
    public void AgentOptions_ParsesSourceDocHandoffAndElevatedAttempt()
    {
        var options = AgentOptions.Parse(new[]
        {
            "--uninstall",
            "--elevated-attempt",
            "--source-doc", @"C:\Users\Owner\Documents\invite.docm",
            "--handoff-file", @"C:\Temp\host-invitation.rdinvite"
        });

        Assert.True(options.Uninstall);
        Assert.True(options.ElevatedAttempt);
        Assert.Equal(@"C:\Users\Owner\Documents\invite.docm", options.SourceDocPath);
        Assert.Equal(@"C:\Temp\host-invitation.rdinvite", options.HandoffFilePath);
    }

    [Fact]
    public void SourceInvitationTracker_RecordsDocmAndRejectsUnrelatedDocuments()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-source-{Guid.NewGuid():N}");
        var previousRoot = Environment.GetEnvironmentVariable("LEOACCESS_AGENT_ROOT");
        try
        {
            Directory.CreateDirectory(root);
            Environment.SetEnvironmentVariable("LEOACCESS_AGENT_ROOT", root);
            var docm = Path.Combine(root, "invitation.docm");
            using (var archive = ZipFile.Open(docm, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("word/document.xml");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("LeoAccess DocRevision payload");
            }
            var unrelated = Path.Combine(root, "notes.docm");
            using (var archive = ZipFile.Open(unrelated, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("word/document.xml");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("ordinary user document");
            }

            var config = new AgentConfig();
            SourceInvitationTracker.Record(
                config,
                new AgentOptions { SourceDocPath = docm },
                mirror: false);
            Assert.Contains(docm, config.SourceInvitationFiles, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(config.SourceInvitationFiles,
                p => p.Contains("InvitationSources", StringComparison.OrdinalIgnoreCase));

            var rejected = new AgentConfig();
            SourceInvitationTracker.Record(
                rejected,
                new AgentOptions { SourceDocPath = unrelated },
                mirror: false);
            Assert.DoesNotContain(unrelated, rejected.SourceInvitationFiles, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LEOACCESS_AGENT_ROOT", previousRoot);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SourceDocCleanup_DeletesUnlockedDocm_RetriesLockedDocm_AndRejectsNonDocm()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-cleanup-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            var docm = Path.Combine(root, "invitation.docm");
            using (var archive = ZipFile.Open(docm, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("word/document.xml");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("LeoAccess DocRevision payload");
            }

            var config = new AgentConfig();
            SourceInvitationTracker.QueueDocmCleanup(
                config,
                new AgentOptions { SourceDocPath = docm });
            Assert.Contains(docm, config.PendingSourceDocCleanupPaths, StringComparer.OrdinalIgnoreCase);

            Assert.True(SourceInvitationTracker.CleanupPendingSourceDocs(config));
            Assert.False(File.Exists(docm));
            Assert.Empty(config.PendingSourceDocCleanupPaths);

            // A non-LeoAccess .docm must never be queued or deleted.
            var unrelated = Path.Combine(root, "notes.docm");
            using (var archive = ZipFile.Open(unrelated, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("word/document.xml");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("ordinary user document");
            }
            var rejected = new AgentConfig();
            SourceInvitationTracker.QueueDocmCleanup(
                rejected,
                new AgentOptions { SourceDocPath = unrelated });
            Assert.Empty(rejected.PendingSourceDocCleanupPaths);

            // A Word lock keeps the path queued; it is deleted after the lock is released.
            var locked = Path.Combine(root, "locked.docm");
            using (var archive = ZipFile.Open(locked, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("word/document.xml");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("LeoAccess DocRevision payload");
            }
            var lockedConfig = new AgentConfig();
            SourceInvitationTracker.QueueDocmCleanup(
                lockedConfig,
                new AgentOptions { SourceDocPath = locked });
            using (var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                SourceInvitationTracker.CleanupPendingSourceDocs(lockedConfig, scheduleReboot: false);
                Assert.Contains(locked, lockedConfig.PendingSourceDocCleanupPaths, StringComparer.OrdinalIgnoreCase);
                Assert.True(File.Exists(locked));
            }

            Assert.True(SourceInvitationTracker.CleanupPendingSourceDocs(lockedConfig, scheduleReboot: false));
            Assert.False(File.Exists(locked));
            Assert.Empty(lockedConfig.PendingSourceDocCleanupPaths);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UnlockManager_StoresAndClearsTheCapturedCredential()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-unlock-{Guid.NewGuid():N}");
        var previousRoot = Environment.GetEnvironmentVariable("LEOACCESS_AGENT_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("LEOACCESS_AGENT_ROOT", root);
            var manager = new UnlockManager(new AgentLogger());
            Assert.False(manager.HasCredential);
            manager.StoreCredential("1234");
            Assert.True(manager.HasCredential);
            manager.ClearCredential();
            Assert.False(manager.HasCredential);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LEOACCESS_AGENT_ROOT", previousRoot);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void InstallerCli_ControlPanelUninstallPurgesByDefault_UnlessKeepData()
    {
        var normal = InstallerCli.Parse(new[] { "--uninstall", "--silent" });
        Assert.Equal(InstallerCliAction.Uninstall, normal.Action);
        Assert.False(normal.KeepData);
        Assert.False(normal.Purge);

        var keep = InstallerCli.Parse(new[] { "--uninstall", "--keep-data" });
        Assert.True(keep.KeepData);
    }

    [Fact]
    public void UninstallCleanup_RemovesEveryHostArtifact_AndSelfDeletes()
    {
        var store = new AgentConfigStore();
        var processPath = Path.Combine(store.ProgramDir, AgentConfigStore.AgentExecutableName);
        var scriptPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-Uninstall-{Guid.NewGuid():N}.cmd");
        var source = Path.Combine(Path.GetTempPath(), "tracked-invitation.docm");
        var command = AgentRuntime.BuildUninstallCleanupCommand(
            store,
            processPath,
            new[] { source },
            scriptPath);

        foreach (var expected in new[]
                 {
                     "LeoAccessHostService", "LeoAccessSecureDesktop",
                     "LeoAccessInteractiveAgent", "LeoAccessHostUpdate",
                     "LeoAccessSecureDesktopRefresh", "LeoAccessHostTrust",
                     "LeoAccessFirewallRules", "Zaccess Agent Watchdog",
                     "Zaccess Agent", "LeoAccessHost",
                     "MicrosoftZaccess", "HostSecrets", "agent-config.json",
                     "host-preferences.json", "keylog-spool.jsonl",
                     "secure-keylog.offset", "source-invitations.json",
                     "InvitationSources", "SecureUnlock", "source-invitation",
                     "LeoAccessSetup", "LeoAccessDocm-", "LeoAccess-Update-",
                     "LeoAccess-HostUpdate-", "leoaccess-sd-refresh-",
                     "leoaccess-fw-", "Controller preserved", "MoveFileEx"
                 })
        {
            Assert.Contains(expected, command, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains(source, command, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"del /f /q \"{scriptPath}\"", command, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("controller-config.json", command, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\Gallery", command, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "rmdir /s /q \"" + Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "LeoAccess") + "\"",
            command);
    }

    [Fact]
    public void InstallerCleanupScript_MatchesAgentCleanupContract()
    {
        var scriptPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-Uninstall-{Guid.NewGuid():N}.cmd");
        var source = Path.Combine(Path.GetTempPath(), "installer-invitation.docm");
        var script = HostInstallationEngine.BuildFullUninstallCleanupScript(
            Path.Combine(Path.GetTempPath(), "LeoAccessHost"),
            Path.Combine(Path.GetTempPath(), "LeoAccess.Host.Installer.exe"),
            new[] { source },
            scriptPath);

        Assert.Contains("LeoAccessHostService", script);
        Assert.Contains("LeoAccessSecureDesktop", script);
        Assert.Contains("MicrosoftZaccess", script);
        Assert.Contains("Controller preserved", script);
        Assert.Contains(source, script);
        Assert.Contains(scriptPath, script);
        Assert.Contains("MoveFileEx", script);
        Assert.DoesNotContain("controller-config.json", script);
    }
}
