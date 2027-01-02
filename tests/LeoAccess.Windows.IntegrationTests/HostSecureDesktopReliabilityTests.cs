using LeoAccess.Contracts.Input;
using LeoAccess.Host.Agent;
using LeoAccess.Media;
using LeoAccess.Media.Input;
using LeoAccess.Media.Windows;
using LeoAccess.Windows;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

/// <summary>
/// Regression coverage for the elevated Windows Script Host popup and the UIPI
/// keyboard/mouse lockup on the normal desktop.
/// </summary>
public sealed class HostSecureDesktopReliabilityTests
{
    [Fact]
    public void AgentInstaller_UsesConsoleFreeCliTasks_WithoutWscriptOrGeneratedVbs()
    {
        var root = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(
            root, "src", "LeoAccess.Host.Agent", "AgentInstaller.cs"));
        var program = File.ReadAllText(Path.Combine(
            root, "src", "LeoAccess.Host.Agent", "Program.cs"));

        var codeOnly = string.Join(
            "\n",
            installer.Split('\n').Where(line =>
            {
                var trimmed = line.TrimStart();
                return !trimmed.StartsWith("//", StringComparison.Ordinal);
            }));

        Assert.DoesNotContain("wscript.exe", codeOnly, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sh.Run ", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("File.WriteAllText(vbsPath", installer, StringComparison.Ordinal);
        Assert.Contains("CleanupLegacyScriptArtifacts", installer, StringComparison.Ordinal);
        Assert.Contains("leoaccess-sd-refresh-*.vbs", installer, StringComparison.Ordinal);
        Assert.Contains("--refresh-secure-desktop-service", installer, StringComparison.Ordinal);
        Assert.Contains("--install-secure-desktop-service", installer, StringComparison.Ordinal);
        Assert.Contains("--provision-firewall-rules", installer, StringComparison.Ordinal);

        Assert.Contains("--refresh-secure-desktop-service", program, StringComparison.Ordinal);
        Assert.Contains("--install-secure-desktop-service", program, StringComparison.Ordinal);
        Assert.Contains("--provision-firewall-rules", program, StringComparison.Ordinal);
    }

    [Fact]
    public void ElevatedWindowUipiFailure_FallsBackToDefaultDesktopPump_AndRecovers()
    {
        var clock = new DateTimeOffset(2027, 1, 2, 3, 0, 0, TimeSpan.Zero);
        var securePrompt = false;
        var direct = new FakeExecutor { ThrowUipi = true };
        var winlogon = new FakeRelay();
        var defaultDesktop = new FakeRelay();
        var executor = new SecureDesktopAwareInputExecutor(
            direct,
            winlogon,
            defaultDesktop,
            () => securePrompt,
            () => clock);

        executor.SendKeyboard(65, 30, isKeyUp: false, isExtendedKey: false);

        Assert.Single(direct.Calls);
        Assert.Single(defaultDesktop.Lines);
        Assert.Equal("K 65 30 down 0", defaultDesktop.Lines[0]);
        Assert.Empty(winlogon.Lines);

        // Within the UIPI window the pump is primary; SendInput is not retried per event.
        executor.SendKeyboard(65, 30, isKeyUp: true, isExtendedKey: false);
        Assert.Single(direct.Calls);
        Assert.Equal(2, defaultDesktop.Lines.Count);

        // Once the elevated window loses focus (or the short window expires), probe
        // normal SendInput again and stop using the SYSTEM pump.
        direct.ThrowUipi = false;
        clock = clock.AddSeconds(6);
        executor.SendMouseAbsolute(1234, 5678);

        Assert.Equal(2, direct.Calls.Count);
        Assert.Equal(2, defaultDesktop.Lines.Count);
    }

    [Fact]
    public void InputPumpPipeNames_AreDistinctPerDesktop()
    {
        Assert.Equal("LeoAccess.SecureInput.2.Default", SecureDesktopInputPump.PipeNameForSession(2, "Default"));
        Assert.Equal("LeoAccess.SecureInput.2.Winlogon", SecureDesktopInputPump.PipeNameForSession(2, "Winlogon"));
    }

    [Fact]
    public void SecureDesktopRelay_SwitchesBackToWinlogon_AndDisconnectsDefaultPump()
    {
        var securePrompt = false;
        var direct = new FakeExecutor { ThrowUipi = true };
        var winlogon = new FakeRelay();
        var defaultDesktop = new FakeRelay();
        var executor = new SecureDesktopAwareInputExecutor(
            direct,
            winlogon,
            defaultDesktop,
            () => securePrompt);

        executor.SendMouseWheel(120, isHorizontal: false);
        Assert.Single(defaultDesktop.Lines);

        securePrompt = true;
        executor.SendMouseWheel(120, isHorizontal: false);

        Assert.Single(winlogon.Lines);
        Assert.True(defaultDesktop.DisconnectCalls > 0);
        Assert.Single(direct.Calls);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LeoAccess.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return directory!.FullName;
    }

    private sealed class FakeExecutor : IWin32InputExecutor
    {
        public bool ThrowUipi { get; set; }
        public List<string> Calls { get; } = [];

        public bool IsInputDesktopAccessible(out string diagnosticReason)
        {
            diagnosticReason = string.Empty;
            return true;
        }

        public IReadOnlyList<MonitorInfo> GetMonitors() => Array.Empty<MonitorInfo>();

        public void SendKeyboard(ushort virtualKeyCode, ushort scanCode, bool isKeyUp, bool isExtendedKey) =>
            Send("keyboard");

        public void SendUnicode(ushort character) => Send("unicode");

        public void SendMouseAbsolute(int sendInputNormalizedX, int sendInputNormalizedY) =>
            Send("mouse-absolute");

        public void SendMouseRelative(int deltaX, int deltaY) => Send("mouse-relative");

        public void SendMouseButton(
            RemoteMouseButton button,
            bool isButtonUp,
            int sendInputNormalizedX,
            int sendInputNormalizedY) => Send("mouse-button");

        public void SendMouseWheel(int wheelDelta, bool isHorizontal) => Send("mouse-wheel");

        private void Send(string name)
        {
            Calls.Add(name);
            if (ThrowUipi)
                throw new Win32InputException("UIPI blocked input.", Win32InputException.ErrorAccessDenied);
        }
    }

    private sealed class FakeRelay : ISecureDesktopInputRelay
    {
        public List<string> Lines { get; } = [];
        public int ConnectCalls { get; private set; }
        public int DisconnectCalls { get; private set; }
        public bool Accept { get; set; } = true;

        public bool EnsureConnected()
        {
            ConnectCalls++;
            return Accept;
        }

        public bool TrySend(string line)
        {
            if (!Accept)
                return false;
            Lines.Add(line);
            return true;
        }

        public void Disconnect() => DisconnectCalls++;
    }
}
