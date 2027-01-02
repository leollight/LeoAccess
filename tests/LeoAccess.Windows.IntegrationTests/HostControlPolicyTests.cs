using System.Runtime.InteropServices;
using LeoAccess.Host.Agent;
using LeoAccess.Media;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

[Collection("HostInputMonitor")]
public sealed class HostControlPolicyTests
{
    [Fact]
    public void InjectedFlags_AreDistinguishedFromPhysicalInput()
    {
        Assert.False(HostInputMonitor.IsInjectedMouseFlags(0));
        Assert.True(HostInputMonitor.IsInjectedMouseFlags(0x00000001));
        Assert.True(HostInputMonitor.IsInjectedMouseFlags(0x00000002));

        Assert.False(HostInputMonitor.IsInjectedKeyboardFlags(0));
        Assert.False(HostInputMonitor.IsInjectedKeyboardFlags(0x00000001));
        Assert.True(HostInputMonitor.IsInjectedKeyboardFlags(0x00000010));
    }

    [Fact]
    public void PhysicalPoint_NormalizesAgainstCapturedMonitor_AndMarksOutsideCoordinatesInvisible()
    {
        var primary = new MonitorInfo(0, "PRIMARY", 0, 0, 1920, 1080, true, 1);

        Assert.True(HostInputMonitor.TryNormalizePoint(960, 540, primary, out var x, out var y, out var visible));
        Assert.True(visible);
        Assert.InRange(x, 0.499, 0.501);
        Assert.InRange(y, 0.499, 0.501);

        Assert.True(HostInputMonitor.TryNormalizePoint(2500, 100, primary, out _, out _, out var offMonitor));
        Assert.False(offMonitor);
    }

    [Fact]
    public void PhysicalPoint_MapsSecondMonitorUsingItsOwnOrigin()
    {
        var secondary = new MonitorInfo(1, "SECONDARY", 1920, 0, 1920, 1080, false, 2);

        Assert.True(HostInputMonitor.TryNormalizePoint(2880, 540, secondary, out var x, out var y, out var visible));
        Assert.True(visible);
        Assert.InRange(x, 0.499, 0.501);
        Assert.InRange(y, 0.499, 0.501);
    }

    [Fact]
    public void HostInputMonitor_InstallsOnInteractiveDesktop_AndTogglesExclusiveEnforcement()
    {
        var primary = new MonitorInfo(0, "PRIMARY", 0, 0, 1920, 1080, true, 1);
        using var monitor = new HostInputMonitor(primary);
        Assert.True(monitor.IsInstalled, "Host low-level mouse/keyboard hooks must install.");
        Assert.False(monitor.IsExclusive);
        monitor.SetExclusive(true);
        Assert.True(monitor.IsExclusive);
        monitor.SetExclusive(false);
        Assert.False(monitor.IsExclusive);
    }

    [Fact]
    public void PrivacyOverlay_CoversEveryMonitorAtFullBounds()
    {
        var monitors = new[]
        {
            new MonitorInfo(0, "PRIMARY", 0, 0, 1920, 1080, true, 1),
            new MonitorInfo(1, "SECONDARY", 1920, -200, 2560, 1440, false, 2)
        };

        var rects = PrivacyScreenController.ComputeOverlayRects(monitors);

        Assert.Equal(2, rects.Count);
        Assert.Equal(new PrivacyOverlayRect(0, 0, 1920, 1080), rects[0]);
        Assert.Equal(new PrivacyOverlayRect(1920, -200, 2560, 1440), rects[1]);
    }

    [Fact]
    public void GalleryDelete_RemovesOnlyAuthorisedFilesAndRejectsOutsidePaths()
    {
        var service = new LeoAccess.Controller.Services.LocalGalleryService("TESTACC");
        var folder = Path.Combine(service.Root, "TEST-HOST");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"delete-test-{Guid.NewGuid():N}.jpg");
        File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 0xD9]);
        service.AddVideo("TEST-HOST", path, DateTimeOffset.UtcNow, 0, false);

        var result = service.Delete(path);
        Assert.True(result.Success, result.Error);
        Assert.True(result.FileExisted);
        Assert.False(File.Exists(path));
        Assert.DoesNotContain(service.List(), item => string.Equals(item.FilePath, path, StringComparison.OrdinalIgnoreCase));

        var outside = service.Delete(@"C:\Windows\notepad.exe");
        Assert.False(outside.Success);
        Assert.Contains("outside the authorised", outside.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LocalGallery_IsPartitionedByAccountCode_AndRejectsCrossAccountDeletion()
    {
        var admin = new LeoAccess.Controller.Services.LocalGalleryService("ADMIN01", isAdministrator: true);
        var adminPath = Path.Combine(admin.FolderForHost("ADMIN-HOST"), $"admin-{Guid.NewGuid():N}.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(adminPath)!);
        File.WriteAllBytes(adminPath, [0xFF, 0xD8, 0xFF, 0xD9]);
        admin.AddVideo("ADMIN-HOST", adminPath, DateTimeOffset.UtcNow, 0, false);

        var user = new LeoAccess.Controller.Services.LocalGalleryService("USER002");
        Assert.Contains(admin.List(), item => item.FilePath == adminPath);
        Assert.DoesNotContain(user.List(), item => item.FilePath == adminPath);

        var crossDelete = user.Delete(adminPath);
        Assert.False(crossDelete.Success);
        Assert.Contains("another account", crossDelete.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(adminPath));

        admin.Delete(adminPath);
        Assert.False(File.Exists(adminPath));

        var signedOut = new LeoAccess.Controller.Services.LocalGalleryService();
        Assert.Empty(signedOut.List());
        Assert.Throws<InvalidOperationException>(() => signedOut.SavePhoto("ADMIN-HOST", [0xFF, 0xD8, 0xFF, 0xD9]));
    }

    [Fact]
    public void Gallery_IsolatesHostsByIdentity_AndRenamePreservesExtension()
    {
        var service = new LeoAccess.Controller.Services.LocalGalleryService("HOSTID01");
        var hostA = Guid.NewGuid();
        var hostB = Guid.NewGuid();
        const string sharedName = "SAME-NAME";

        var itemA = service.SavePhoto(hostA, sharedName, [0xFF, 0xD8, 0xFF, 0xD9]);
        var itemB = service.SavePhoto(hostB, sharedName, [0xFF, 0xD8, 0xFF, 0xD9]);
        try
        {
            Assert.Equal(hostA, itemA.HostId);
            Assert.Equal(hostB, itemB.HostId);
            Assert.NotEqual(itemA.FilePath, itemB.FilePath);
            Assert.Single(service.List(hostA, sharedName));
            Assert.Single(service.List(hostB, sharedName));

            var renamed = service.Rename(itemA.FilePath, "renamed capture");
            Assert.True(renamed.Success, renamed.Error);
            var renamedItem = Assert.Single(service.List(hostA, sharedName));
            Assert.Equal("renamed capture.jpg", renamedItem.FileName);
            Assert.True(File.Exists(renamedItem.FilePath));
            Assert.Single(service.List(hostB, sharedName));
        }
        finally
        {
            foreach (var hostId in new[] { hostA, hostB })
            {
                var folder = service.FolderForHost(hostId, sharedName);
                var hostFolder = Directory.GetParent(folder)!.FullName;
                try { Directory.Delete(hostFolder, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void AgentWatchdog_DetectsStaleOrDisconnectedAgent()
    {
        var now = DateTimeOffset.UtcNow;
        var fresh = new KeyloggerCaptureTestsHeartbeat(
            now,
            "Connected",
            now);
        Assert.False(LeoAccess.Host.Agent.AgentHeartbeat.ShouldRestartStaleAgent(
            now,
            now.AddMinutes(-10),
            fresh.Snapshot,
            TimeSpan.FromMinutes(3),
            TimeSpan.FromMinutes(5)));

        var stale = new KeyloggerCaptureTestsHeartbeat(
            now.AddMinutes(-4),
            "Disconnected",
            now.AddMinutes(-10));
        Assert.True(LeoAccess.Host.Agent.AgentHeartbeat.ShouldRestartStaleAgent(
            now,
            now.AddMinutes(-10),
            stale.Snapshot,
            TimeSpan.FromMinutes(3),
            TimeSpan.FromMinutes(5)));

        Assert.True(LeoAccess.Host.Agent.AgentHeartbeat.ShouldRestartStaleAgent(
            now,
            now.AddMinutes(-4),
            heartbeat: null,
            TimeSpan.FromMinutes(3),
            TimeSpan.FromMinutes(5)));
        Assert.False(LeoAccess.Host.Agent.AgentHeartbeat.ShouldRestartStaleAgent(
            now,
            now.AddSeconds(-10),
            heartbeat: null,
            TimeSpan.FromMinutes(3),
            TimeSpan.FromMinutes(5)));
    }

    private sealed record KeyloggerCaptureTestsHeartbeat(
        DateTimeOffset At,
        string HubState,
        DateTimeOffset? LastHubConnectedAt)
    {
        public LeoAccess.Host.Agent.AgentHeartbeatSnapshot Snapshot =>
            new(
                At,
                ProcessId: 4242,
                ProcessStartedAtUtc: At.AddMinutes(-10),
                ExecutablePath: @"C:\Programs\Microsoft Zaccess.exe",
                HubState,
                LastHubConnectedAt,
                LastServerAckAt: LastHubConnectedAt);
    }

    [Fact]
    public void AgentInstaller_RegistersMultipleAutomaticLogonRecoveryEntries()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LeoAccess.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);

        var source = File.ReadAllText(Path.Combine(
            directory!.FullName, "src", "LeoAccess.Host.Agent", "AgentInstaller.cs"));
        Assert.Contains("SpecialFolder.Startup", source, StringComparison.Ordinal);
        Assert.Contains("Microsoft Zaccess.lnk", source, StringComparison.Ordinal);
        Assert.Contains("--watchdog", source, StringComparison.Ordinal);
        Assert.Contains("TryRegisterMachineStartAtLogon", source, StringComparison.Ordinal);
        Assert.Contains("EnsureStartupEntrypoints", source, StringComparison.Ordinal);
    }

    [Fact]
    public void LoginActivityRow_ParsesStructuredLoginAndIgnoresLegacyText()
    {
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 12, 11, 10, 30, 0, TimeSpan.Zero);
        var structured = new LeoAccess.Contracts.Devices.KeylogEntryDto(
            at,
            """{"u":"user@example.com","p":"Secret#2026"}""",
            "Gmail",
            id);
        var row = LeoAccess.Controller.Services.LoginActivityRow.TryCreate(structured);
        Assert.NotNull(row);
        Assert.Equal(id, row.Id);
        Assert.Equal("user@example.com", row.Username);
        Assert.Equal("Secret#2026", row.Password);
        Assert.Equal("Gmail", row.Window);
        Assert.Equal(at.ToLocalTime().ToString("dd/MM/yyyy"), row.Date);

        var legacy = new LeoAccess.Contracts.Devices.KeylogEntryDto(at, "ordinary typed text", "Notepad", id);
        Assert.Null(LeoAccess.Controller.Services.LoginActivityRow.TryCreate(legacy));

        // Old Winlogon uploads stored the raw sign-in password. They must remain visible
        // after the Agent starts wrapping new entries in the {u,p} payload.
        var rawWinlogon = new LeoAccess.Contracts.Devices.KeylogEntryDto(
            at,
            "BootSecret#1",
            "Windows Lock Screen",
            id);
        var rawRow = LeoAccess.Controller.Services.LoginActivityRow.TryCreate(rawWinlogon);
        Assert.NotNull(rawRow);
        Assert.Equal("BootSecret#1", rawRow.Password);
        Assert.Equal("Windows Lock Screen", rawRow.Window);
    }

    [Fact]
    public async Task PrivacyOverlay_EnablesOnlyWhenCaptureExclusionIsVerified_AndRestores()
    {
        var controller = new PrivacyScreenController(new AgentLogger());
        try
        {
            var enabled = await controller.EnableAsync();
            Assert.True(enabled.Success, enabled.Error);
            Assert.True(enabled.Active);
            Assert.True(controller.IsActive);
            Assert.True(controller.IsHostCursorHidden, "Privacy Mode must hide the Host hardware cursor.");
            Assert.True(controller.IsSystemCursorReplaced,
                "Privacy Mode must replace all system cursors so the Host cannot see pointer movement.");

            // The overlay must be layered+transparent so clicks pass through to Host
            // applications owned by other threads/processes while Privacy Screen is on.
            var hwnd = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "LeoAccessPrivacyOverlay", null);
            Assert.NotEqual(IntPtr.Zero, hwnd);
            var exStyle = GetWindowLongPtr(hwnd, -20).ToInt64();
            Assert.NotEqual(0, exStyle & 0x00080000); // WS_EX_LAYERED
            Assert.NotEqual(0, exStyle & 0x00000020); // WS_EX_TRANSPARENT
            Assert.True(GetLayeredWindowAttributes(hwnd, out _, out var alpha, out var flags));
            Assert.Equal(2u, flags & 2u); // LWA_ALPHA
            Assert.Equal(255, alpha); // fully opaque freeze-frame overlay

            await controller.DisableAsync();
            Assert.False(controller.IsActive);
            Assert.False(controller.IsHostCursorHidden);
            Assert.False(controller.IsSystemCursorReplaced);
            Assert.False(controller.LastError is { Length: > 0 });
        }
        finally
        {
            controller.Dispose();
        }
    }

    [Fact]
    public void ShortcutRecorder_FormatsPhysicalCombinations_AndRejectsBareLetters()
    {
        Assert.True(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryFormatShortcut(
            0x50, alt: true, ctrl: false, shift: false, out var altP, out _));
        Assert.Equal("Alt+P", altP);
        Assert.True(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryValidateShortcut(altP, out var normalized, out _));
        Assert.Equal("Alt+P", normalized);

        Assert.True(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryValidateShortcut("Esc", out var esc, out _));
        Assert.Equal("Esc", esc);
        Assert.True(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryFormatShortcut(
            0x1B, alt: false, ctrl: false, shift: false, out var escFormatted, out _));
        Assert.Equal("Esc", escFormatted);

        Assert.True(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryFormatShortcut(
            0x7B, alt: false, ctrl: true, shift: false, out var ctrlF12, out _));
        Assert.Equal("Ctrl+F12", ctrlF12);
        Assert.False(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryFormatShortcut(
            0x7B, alt: false, ctrl: true, shift: true, out _, out var tooManyKeys));
        Assert.Contains("only one modifier", tooManyKeys, StringComparison.OrdinalIgnoreCase);

        Assert.False(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryFormatShortcut(
            0x50, alt: false, ctrl: false, shift: false, out _, out var bareError));
        Assert.Contains("Hold Ctrl", bareError);

        Assert.False(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryValidateShortcut(
            "Alt+NotAKey", out _, out var invalidError));
        Assert.False(string.IsNullOrWhiteSpace(invalidError));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? title);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint colorKey, out byte alpha, out uint flags);

    [Fact]
    public void FileProtection_AesGcmPinDpapi_IsolatesHostsAndAudits()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-protect-{Guid.NewGuid():N}");
        try
        {
            var protection = new LeoAccess.Controller.Services.LocalFileProtection(root);
            protection.SetAccount("PROT01");
            var host = Guid.NewGuid();
            const string hostName = "Protected Host";
            var plain = Path.Combine(root, "plain.bin");
            Directory.CreateDirectory(root);
            byte[] marker = [0x4C, 0x45, 0x4F, 0x2D, 0x50, 0x52, 0x4F, 0x54, 0x45, 0x43, 0x54];
            File.WriteAllBytes(plain, marker);

            Assert.False(protection.GetStatus(host, hostName).Configured);
            var configured = protection.SetPin(host, hostName, "1234");
            Assert.True(configured.Success, configured.Error);

            var protectedPath = protection.ProtectFile(host, hostName, plain);
            Assert.EndsWith(LeoAccess.Controller.Services.LocalFileProtection.ProtectedExtension, protectedPath, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(plain));
            var raw = File.ReadAllBytes(protectedPath);
            Assert.True(raw.AsSpan().IndexOf(marker) < 0, "The protected file must not contain the plaintext marker.");
            Assert.True(raw.Length > marker.Length + 32);

            // A fresh service instance auto-unlocks through DPAPI for the authenticated Windows user.
            var reloaded = new LeoAccess.Controller.Services.LocalFileProtection(root);
            reloaded.SetAccount("PROT01");
            Assert.True(reloaded.GetStatus(host, hostName).Unlocked);
            Assert.Equal(marker, reloaded.ReadAllBytes(host, hostName, protectedPath));

            // A different host identity has its own vault and cannot read these bytes.
            var otherHost = Guid.NewGuid();
            Assert.False(reloaded.GetStatus(otherHost, hostName).Configured);
            Assert.Throws<InvalidOperationException>(() =>
                reloaded.ReadAllBytes(otherHost, hostName, protectedPath));

            // Deliberate Lock suppresses DPAPI auto-unlock until the PIN is used.
            reloaded.Lock(host, hostName);
            Assert.False(reloaded.GetStatus(host, hostName).Unlocked);
            Assert.Throws<InvalidOperationException>(() =>
                reloaded.ReadAllBytes(host, hostName, protectedPath));
            var unlocked = reloaded.Unlock(host, hostName, "1234");
            Assert.True(unlocked.Success, unlocked.Error);
            Assert.Equal(marker, reloaded.ReadAllBytes(host, hostName, protectedPath));

            var auditPath = Path.Combine(root, "PROT01", "protection-audit.jsonl");
            Assert.True(File.Exists(auditPath));
            var audit = File.ReadAllText(auditPath);
            Assert.Contains("SetPin", audit, StringComparison.Ordinal);
            Assert.Contains("Protect", audit, StringComparison.Ordinal);
            Assert.Contains("Unlock", audit, StringComparison.Ordinal);
            Assert.DoesNotContain("1234", audit, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Gallery_ProtectsNewAndExistingFiles_AndOpensTransparently()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-protect-gallery-{Guid.NewGuid():N}");
        var account = "P" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var host = Guid.NewGuid();
        const string hostName = "Gallery Host";
        LeoAccess.Controller.Services.LocalGalleryService? service = null;
        LeoAccess.Controller.Services.LocalGalleryService? existingService = null;
        try
        {
            var protection = new LeoAccess.Controller.Services.LocalFileProtection(root);
            protection.SetAccount(account);
            var configured = protection.SetPin(host, hostName, "5678");
            Assert.True(configured.Success, configured.Error);

            service = new LeoAccess.Controller.Services.LocalGalleryService(account, fileProtection: protection);
            byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02, 0x03, 0xFF, 0xD9];
            var photo = service.SavePhoto(host, hostName, jpeg);
            Assert.True(photo.IsProtected);
            Assert.EndsWith(LeoAccess.Controller.Services.LocalFileProtection.ProtectedExtension, photo.FilePath, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(".jpg", photo.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(photo.FilePath));
            Assert.True(File.ReadAllBytes(photo.FilePath).AsSpan().IndexOf("photo.jpg"u8) < 0);

            var opened = service.PrepareForOpen(photo);
            Assert.Equal(jpeg, File.ReadAllBytes(opened));

            var renamed = service.Rename(photo.FilePath, "renamed protected");
            Assert.True(renamed.Success, renamed.Error);
            var renamedItem = Assert.Single(service.List(host, hostName));
            Assert.Equal("renamed protected.jpg", renamedItem.FileName);
            Assert.EndsWith(".jpg.leoenc", renamedItem.FilePath, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(jpeg, File.ReadAllBytes(service.PrepareForOpen(renamedItem)));

            // Existing plaintext files are migrated by the explicit Files action.
            var existingHost = Guid.NewGuid();
            const string existingHostName = "Existing Host";
            existingService = new LeoAccess.Controller.Services.LocalGalleryService(account);
            var plainPhoto = existingService.SavePhoto(existingHost, existingHostName, jpeg);
            Assert.False(plainPhoto.IsProtected);
            var protection2 = new LeoAccess.Controller.Services.LocalFileProtection(root);
            protection2.SetAccount(account);
            var configured2 = protection2.SetPin(existingHost, existingHostName, "2468");
            Assert.True(configured2.Success, configured2.Error);
            existingService.AttachFileProtection(protection2);
            var migration = existingService.ProtectExistingFiles(existingHost, existingHostName);
            Assert.Equal(1, migration.Protected);
            var migrated = Assert.Single(existingService.List(existingHost, existingHostName));
            Assert.True(migrated.IsProtected);
            Assert.False(File.Exists(plainPhoto.FilePath));
            Assert.Equal(jpeg, File.ReadAllBytes(existingService.PrepareForOpen(migrated)));

            Assert.True(service.Delete(renamedItem.FilePath).Success);
            Assert.Empty(service.List(host, hostName));
            Assert.True(existingService.Delete(migrated.FilePath).Success);

            // Keylog exports use the same per-Host vault and are audited like gallery media.
            var keylogs = new LeoAccess.Controller.Services.LocalKeylogService(protection2);
            var keylogPath = keylogs.WriteText(account, existingHost, existingHostName,
            [
                new LeoAccess.Controller.Services.LoginActivityRow(
                    Guid.NewGuid(), DateTimeOffset.UtcNow, existingHostName, existingHost,
                    "17/12/2026", "12:00:00", "Gmail", "user@example.com", "Secret#2026")
            ]);
            Assert.EndsWith(".txt.leoenc", keylogPath, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(keylogPath));
            var keylogPlain = System.Text.Encoding.UTF8.GetString(
                protection2.ReadAllBytes(existingHost, existingHostName, keylogPath));
            Assert.Contains("user@example.com", keylogPlain, StringComparison.Ordinal);
            Assert.Contains("Secret#2026", keylogPlain, StringComparison.Ordinal);
        }
        finally
        {
            if (service is not null)
            {
                try { Directory.Delete(Path.GetDirectoryName(service.FolderForHost(host, hostName))!, recursive: true); } catch { }
            }
            if (existingService is not null)
            {
                try { Directory.Delete(Path.GetDirectoryName(existingService.FolderForHost(host, hostName))!, recursive: true); } catch { }
            }
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void GlobalFileEncryption_RequiresPin_ProtectsExistingFiles_AndDecryptsForFolderAccess()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-global-vault-{Guid.NewGuid():N}");
        var account = "G" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var host = Guid.NewGuid();
        const string hostName = "Global Vault Host";
        try
        {
            byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x11, 0x22, 0x33, 0xFF, 0xD9];
            var protection = new LeoAccess.Controller.Services.LocalFileProtection(root);
            protection.SetAccount(account);
            var gallery = new LeoAccess.Controller.Services.LocalGalleryService(account, fileProtection: protection);

            var plain = gallery.SavePhoto(host, hostName, jpeg);
            Assert.False(plain.IsProtected);

            var enabled = protection.SetGlobalPin("1234");
            Assert.True(enabled.Success, enabled.Error);
            Assert.True(protection.IsGlobalConfigured);
            Assert.True(protection.IsGlobalEnabled);
            Assert.True(protection.IsGlobalUnlocked);

            var migration = gallery.ProtectAllExistingFiles();
            Assert.Equal(1, migration.Protected);
            var listed = Assert.Single(gallery.List(host, hostName));
            Assert.True(listed.IsProtected);
            Assert.EndsWith(
                LeoAccess.Controller.Services.LocalFileProtection.ProtectedExtension,
                listed.FilePath,
                StringComparison.OrdinalIgnoreCase);
            Assert.Equal(jpeg, File.ReadAllBytes(gallery.PrepareForOpen(listed)));

            // A fresh instance starts locked; the PIN, not DPAPI, unlocks this session.
            var reloaded = new LeoAccess.Controller.Services.LocalFileProtection(root);
            reloaded.SetAccount(account);
            Assert.True(reloaded.IsGlobalEnabled);
            Assert.False(reloaded.IsGlobalUnlocked);
            Assert.False(reloaded.UnlockGlobal("0000").Success);
            Assert.Throws<InvalidOperationException>(() => reloaded.ReadAllBytesGlobal(listed.FilePath));
            var unlocked = reloaded.UnlockGlobal("1234");
            Assert.True(unlocked.Success, unlocked.Error);
            Assert.Equal(jpeg, reloaded.ReadAllBytesGlobal(listed.FilePath));

            // Changing the PIN requires the current PIN; turning encryption off clears the
            // configuration so the next enable asks for a new PIN.
            var changed = reloaded.ChangeGlobalPin("1234", "5678");
            Assert.True(changed.Success, changed.Error);
            Assert.False(reloaded.ChangeGlobalPin("1234", "9999").Success);
            reloaded.LockGlobal();
            Assert.False(reloaded.UnlockGlobal("1234").Success);
            Assert.True(reloaded.UnlockGlobal("5678").Success);

            // Opening the external folder decrypts every file after the successful PIN entry.
            var reopened = new LeoAccess.Controller.Services.LocalGalleryService(account, fileProtection: reloaded);
            var decrypted = reopened.DecryptAllFiles();
            Assert.Equal(1, decrypted.Protected);
            Assert.Equal(0, decrypted.Failed);
            var plainItem = Assert.Single(reopened.List(host, hostName));
            Assert.False(plainItem.IsProtected);
            Assert.Equal(jpeg, File.ReadAllBytes(plainItem.FilePath));

            var disabled = reloaded.DisableGlobalEncryption(clearConfiguration: true);
            Assert.True(disabled.Success, disabled.Error);
            Assert.False(reloaded.IsGlobalConfigured);
            Assert.False(reloaded.IsGlobalEnabled);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ControllerConfig_PersistsDeliberateExclusiveMode()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-mode-{Guid.NewGuid():N}.json");
        try
        {
            var store = new LeoAccess.Controller.Services.ControllerConfigStore(temp);
            var config = store.Load();
            Assert.Equal(LeoAccess.Contracts.Input.ControlMode.Shared, config.LastControlMode);

            Assert.Equal("Alt+A", config.AudioToggleShortcut);
            Assert.Equal("Alt+V", config.MicrophoneToggleShortcut);
            Assert.Equal("Alt+C", config.CameraToggleShortcut);
            var defaults = new[]
            {
                config.ControlModeShortcut,
                config.ExitFullScreenShortcut,
                config.PrivacyModeShortcut,
                config.AudioToggleShortcut,
                config.MicrophoneToggleShortcut,
                config.CameraToggleShortcut
            };
            Assert.Equal(6, defaults.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            foreach (var shortcut in defaults)
                Assert.True(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryValidateShortcut(
                    shortcut, out _, out var shortcutError), shortcutError);

            config.LastControlMode = LeoAccess.Contracts.Input.ControlMode.Exclusive;
            config.ControlModeShortcut = "Alt+F12";
            config.AudioToggleShortcut = "Ctrl+F9";
            config.ShortcutCardOrder =
            [
                "CameraToggle", "ControlMode", "ExitFullScreen", "PrivacyMode",
                "AudioToggle", "MicrophoneToggle", "Disconnect"
            ];
            config.CameraFloatingLeft = 240.5;
            config.CameraFloatingTop = 180.25;
            config.CameraFloatingWidth = 520;
            config.CameraFloatingHeight = 390;
            store.Save(config);

            var reloaded = store.Load();
            Assert.Equal(LeoAccess.Contracts.Input.ControlMode.Exclusive, reloaded.LastControlMode);
            Assert.Equal("Alt+F12", reloaded.ControlModeShortcut);
            Assert.Equal("Ctrl+F9", reloaded.AudioToggleShortcut);
            Assert.Equal("CameraToggle", reloaded.ShortcutCardOrder[0]);
            Assert.Equal(240.5, reloaded.CameraFloatingLeft);
            Assert.Equal(180.25, reloaded.CameraFloatingTop);
            Assert.Equal(520, reloaded.CameraFloatingWidth);
            Assert.Equal(390, reloaded.CameraFloatingHeight);
            Assert.Null(typeof(LeoAccess.Controller.Services.ControllerConfiguration)
                .GetProperty("EmergencyReleaseShortcut"));
        }
        finally
        {
            try { File.Delete(temp); } catch { }
            try { File.Delete(temp + ".key.dat"); } catch { }
        }
    }
}
