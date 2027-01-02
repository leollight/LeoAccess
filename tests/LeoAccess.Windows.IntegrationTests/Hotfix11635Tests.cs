using LeoAccess.Controller.Services;
using LeoAccess.Host.Agent;
using LeoAccess.Windows;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class Hotfix11635Tests
{
    [Fact]
    public void SecureDesktopTrust_RegistersExactPath_PreservesOldHash_AndPrunes()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-sd-trust-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var manifest = Path.Combine(root, "secure-desktop-clients.json");
        var exe = Path.Combine(root, "Microsoft Zaccess.exe");
        try
        {
            File.WriteAllText(exe, "old-agent");
            Assert.True(SecureDesktopClientTrust.TryWriteManifestAt(manifest, applyAcl: false, exe));
            Assert.True(SecureDesktopClientTrust.IsTrustedAt(manifest, exe, out _));

            File.WriteAllText(exe, "new-agent");
            Assert.False(SecureDesktopClientTrust.IsTrustedAt(manifest, exe, out _));

            var newHash = SecureDesktopClientTrust.ComputeSha256(exe);
            Assert.True(SecureDesktopClientTrust.TryRegisterExactPathAt(
                manifest, exe, newHash, out var registerDetail, applyAcl: false), registerDetail);
            Assert.True(SecureDesktopClientTrust.IsTrustedAt(manifest, exe, out _));

            // An interrupted update can roll back to the previous binary because the
            // old hash remains valid until the new Agent prunes it.
            File.WriteAllText(exe, "old-agent");
            Assert.True(SecureDesktopClientTrust.IsTrustedAt(manifest, exe, out _));

            Assert.True(SecureDesktopClientTrust.TryPruneExactPathAt(
                manifest, exe, newHash, out var pruneDetail, applyAcl: false), pruneDetail);
            Assert.False(SecureDesktopClientTrust.IsTrustedAt(manifest, exe, out _));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SecureDesktopTrust_RejectsInvalidHash_AndUnregisteredPath()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-sd-trust-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var manifest = Path.Combine(root, "secure-desktop-clients.json");
        var exe = Path.Combine(root, "Microsoft Zaccess.exe");
        var other = Path.Combine(root, "Other.exe");
        try
        {
            File.WriteAllText(exe, "agent");
            File.WriteAllText(other, "other");
            Assert.True(SecureDesktopClientTrust.TryWriteManifestAt(manifest, applyAcl: false, exe));
            Assert.False(SecureDesktopClientTrust.TryRegisterExactPathAt(
                manifest, exe, "not-a-hash", out _, applyAcl: false));
            Assert.False(SecureDesktopClientTrust.IsTrustedAt(manifest, other, out var detail));
            Assert.Contains("not registered", detail);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PrivacyCursorMarker_RestoresCursors_AndIsDeleted()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"leo-privacy-cursor-{Guid.NewGuid():N}.marker");
        try
        {
            File.WriteAllText(marker, DateTimeOffset.UtcNow.ToString("O"));
            var restored = false;
            Assert.True(PrivacyScreenController.RecoverAbandonedCursorState(
                marker,
                () => restored = true));
            Assert.True(restored);
            Assert.False(File.Exists(marker));
            Assert.False(PrivacyScreenController.RecoverAbandonedCursorState(
                marker,
                () => restored = false));
        }
        finally
        {
            try { File.Delete(marker); } catch { }
        }
    }

    [Fact]
    public void VideoThumbnailSidecars_AreBounded_AndOrphanTempsAreSwept()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-video-thumb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var plain = Path.Combine(root, "clip.mp4");
            var protectedPath = plain + LocalFileProtection.ProtectedExtension;
            Assert.EndsWith(".mp4.thumb.jpg", LocalGalleryService.VideoThumbnailPath(plain, false));
            Assert.EndsWith(".mp4.leoenc.thumb.jpg.leoenc",
                LocalGalleryService.VideoThumbnailPath(protectedPath, true));

            var oldTemp = Path.Combine(root, "leo-video-thumb-old.mp4");
            var newTemp = Path.Combine(root, "leo-video-thumb-new.mp4");
            File.WriteAllText(oldTemp, "old");
            File.WriteAllText(newTemp, "new");
            File.SetLastWriteTimeUtc(oldTemp, DateTime.UtcNow.AddHours(-2));
            File.SetLastWriteTimeUtc(newTemp, DateTime.UtcNow);

            var removed = LocalGalleryService.SweepOrphanedVideoThumbnailTemps(
                root,
                TimeSpan.FromHours(1));
            Assert.Equal(1, removed);
            Assert.False(File.Exists(oldTemp));
            Assert.True(File.Exists(newTemp));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ProtectedVideoThumbnailSidecar_IsEncryptedAtRest_AndReadsBack()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-thumb-vault-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var protection = new LocalFileProtection(root);
            protection.SetAccount("HOTFIX1");
            var hostId = Guid.NewGuid();
            const string hostName = "Thumbnail Host";
            var configured = protection.SetPin(hostId, hostName, "2468");
            Assert.True(configured.Success, configured.Error);

            var plaintext = new byte[512];
            Random.Shared.NextBytes(plaintext);
            var sidecar = Path.Combine(root, "clip.mp4.leoenc.thumb.jpg.leoenc");
            protection.ProtectBytesToFile(hostId, hostName, plaintext, sidecar);

            Assert.True(File.Exists(sidecar));
            Assert.False(File.ReadAllBytes(sidecar).SequenceEqual(plaintext));
            Assert.Equal(plaintext, protection.ReadAllBytes(hostId, hostName, sidecar, auditAccess: false));
            protection.Dispose();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HostUpdateScript_StagesNextHelper_ForElevatedSwap()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-helpers-next-{Guid.NewGuid():N}");
        var payload = Path.Combine(root, "payload");
        var helper = Path.Combine(payload, "Helper");
        Directory.CreateDirectory(helper);
        try
        {
            File.WriteAllText(Path.Combine(payload, "LeoAccess.Host.Agent.exe"), "agent");
            File.WriteAllText(Path.Combine(helper, "LeoAccess.Host.Agent.exe"), "helper");
            var script = HostUpdateLauncher.BuildFileUpdaterScript(
                payload,
                Path.Combine(root, "staging"),
                Path.Combine(root, "target"),
                "LeoAccess.Host.Agent.exe",
                processId: 4242);

            Assert.Contains("Helper.next", script);
            Assert.Contains("Copy-Item -LiteralPath", script);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UninstallCleanup_RemovesHostArtifacts_ButNeverControllerSiblings()
    {
        var store = new AgentConfigStore();
        var processPath = Path.Combine(store.ProgramDir, AgentConfigStore.AgentExecutableName);
        var command = AgentRuntime.BuildUninstallCleanupCommand(store, processPath);

        Assert.Contains("secure-desktop-clients.json", command);
        Assert.Contains("SecureUnlock", command);
        Assert.Contains("MicrosoftZaccess", command);
        Assert.Contains(@"\Helper", command);
        Assert.Contains("Controller preserved", command);
        Assert.DoesNotContain("controller-config.json", command);
        Assert.DoesNotContain("\\Gallery", command);
        var controllerParent = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "LeoAccess");
        Assert.DoesNotContain(
            "rmdir /s /q \"" + controllerParent + "\"",
            command);
    }

    [Fact]
    public void ErrorMapper_DistinguishesRevokedPendingAndUserEndedSessions()
    {
        Assert.Equal(
            "Access to this computer was revoked.",
            LeoAccess.Controller.Services.UserFriendlyErrorMapper.ToFriendlyMessage("DEVICE_REVOKED: denied"));
        Assert.Equal(
            "This Host is waiting for administrator approval.",
            LeoAccess.Controller.Services.UserFriendlyErrorMapper.ToFriendlyMessage("DEVICE_PENDING_APPROVAL: denied"));
        Assert.Equal(
            "The remote session was ended.",
            LeoAccess.Controller.Services.UserFriendlyErrorMapper.ToFriendlyMessage("Terminated by LEO ACCESS User"));
        Assert.Equal(
            "The Host was updated with a new invitation; reconnecting.",
            LeoAccess.Controller.Services.UserFriendlyErrorMapper.ToFriendlyMessage("RE_ENROLLED_KEY_ROTATED"));
    }

    [Fact]
    public void DispatcherPolicy_TreatsMemoryAndRuntimeCorruptionAsFatal()
    {
        Assert.True(LeoAccess.Controller.App.IsFatalDispatcherException(new OutOfMemoryException()));
        Assert.True(LeoAccess.Controller.App.IsFatalDispatcherException(new BadImageFormatException()));
        Assert.False(LeoAccess.Controller.App.IsFatalDispatcherException(new IOException("network")));
        Assert.False(LeoAccess.Controller.App.IsFatalDispatcherException(new InvalidOperationException("validation")));
    }
}
