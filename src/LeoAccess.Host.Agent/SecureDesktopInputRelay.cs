using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using LeoAccess.Contracts.Input;
using LeoAccess.Media;
using LeoAccess.Media.Input;
using LeoAccess.Media.Windows;
using LeoAccess.Windows;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Input executor that sends normal desktop input through Win32 SendInput but forwards
/// events to the SYSTEM secure-desktop input pump while a UAC consent prompt is active.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class SecureDesktopAwareInputExecutor : IWin32InputExecutor, IDisposable
{
    private static readonly TimeSpan UipiFallbackWindow = TimeSpan.FromSeconds(5);

    private readonly IWin32InputExecutor _fallback;
    private readonly ISecureDesktopInputRelay _relay;
    private readonly ISecureDesktopInputRelay _defaultDesktopRelay;
    private readonly Func<bool> _isSecurePromptPresent;
    private readonly Func<DateTimeOffset> _utcNow;
    private DateTimeOffset _uipiFallbackUntilUtc = DateTimeOffset.MinValue;

    public SecureDesktopAwareInputExecutor()
        : this(
            new Win32SendInputExecutor(),
            new SecureDesktopInputRelay("Winlogon"),
            new SecureDesktopInputRelay("Default"),
            () => LockScreenCaptureState.IsSecurePromptPresent,
            () => DateTimeOffset.UtcNow)
    {
    }

    internal SecureDesktopAwareInputExecutor(
        IWin32InputExecutor fallback,
        ISecureDesktopInputRelay winlogonRelay,
        ISecureDesktopInputRelay defaultDesktopRelay,
        Func<bool>? isSecurePromptPresent = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _fallback = fallback;
        _relay = winlogonRelay;
        _defaultDesktopRelay = defaultDesktopRelay;
        _isSecurePromptPresent = isSecurePromptPresent ?? (() => LockScreenCaptureState.IsSecurePromptPresent);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    private bool SecureDesktopActive => _isSecurePromptPresent();

    public bool IsInputDesktopAccessible(out string diagnosticReason)
    {
        if (SecureDesktopActive)
        {
            _relay.EnsureConnected();
            diagnosticReason = string.Empty;
            return true;
        }

        return _fallback.IsInputDesktopAccessible(out diagnosticReason);
    }

    public IReadOnlyList<MonitorInfo> GetMonitors() => _fallback.GetMonitors();

    public void SendKeyboard(ushort virtualKeyCode, ushort scanCode, bool isKeyUp, bool isExtendedKey) =>
        SendWithUipiFallback(
            () => _fallback.SendKeyboard(virtualKeyCode, scanCode, isKeyUp, isExtendedKey),
            $"K {virtualKeyCode} {scanCode} {(isKeyUp ? "up" : "down")} {(isExtendedKey ? 1 : 0)}");

    public void SendUnicode(ushort character) =>
        SendWithUipiFallback(
            () => _fallback.SendUnicode(character),
            $"U {character}");

    public void SendMouseAbsolute(int sendInputNormalizedX, int sendInputNormalizedY) =>
        SendWithUipiFallback(
            () => _fallback.SendMouseAbsolute(sendInputNormalizedX, sendInputNormalizedY),
            $"M {sendInputNormalizedX} {sendInputNormalizedY}");

    public void SendMouseRelative(int deltaX, int deltaY) =>
        SendWithUipiFallback(
            () => _fallback.SendMouseRelative(deltaX, deltaY),
            $"R {deltaX} {deltaY}");

    public void SendMouseButton(
        RemoteMouseButton button,
        bool isButtonUp,
        int sendInputNormalizedX,
        int sendInputNormalizedY) =>
        SendWithUipiFallback(
            () => _fallback.SendMouseButton(button, isButtonUp, sendInputNormalizedX, sendInputNormalizedY),
            $"B {(int)button} {(isButtonUp ? "up" : "down")} {sendInputNormalizedX} {sendInputNormalizedY}");

    public void SendMouseWheel(int wheelDelta, bool isHorizontal) =>
        SendWithUipiFallback(
            () => _fallback.SendMouseWheel(wheelDelta, isHorizontal),
            $"W {wheelDelta} {(isHorizontal ? 1 : 0)}");

    /// <summary>
    /// Routes normal input through SendInput. When Windows UIPI rejects it with
    /// ERROR_ACCESS_DENIED because an elevated window has focus, the same event is replayed
    /// through a SYSTEM input pump attached to the normal Default desktop. The pump stays
    /// primary for a short window so a burst of events does not throw per keystroke, then
    /// normal SendInput is probed again.
    /// </summary>
    private void SendWithUipiFallback(Action directSend, string relayLine)
    {
        if (SecureDesktopActive)
        {
            _uipiFallbackUntilUtc = DateTimeOffset.MinValue;
            _defaultDesktopRelay.Disconnect();
            if (_relay.TrySend(relayLine))
                return;

            directSend();
            return;
        }

        var now = _utcNow();
        if (now < _uipiFallbackUntilUtc && TrySendViaDefault(relayLine))
            return;

        try
        {
            directSend();
            _uipiFallbackUntilUtc = DateTimeOffset.MinValue;
        }
        catch (Win32InputException ex) when (ex.Win32Error == Win32InputException.ErrorAccessDenied)
        {
            if (TrySendViaDefault(relayLine))
            {
                _uipiFallbackUntilUtc = now.Add(UipiFallbackWindow);
                return;
            }

            throw;
        }
    }

    private bool TrySendViaDefault(string relayLine) =>
        _defaultDesktopRelay.TrySend(relayLine)
        || (_defaultDesktopRelay.EnsureConnected() && _defaultDesktopRelay.TrySend(relayLine));

    public void Dispose()
    {
        try { _relay.Disconnect(); } catch { }
        try { _defaultDesktopRelay.Disconnect(); } catch { }
    }
}

/// <summary>
/// Test seam for the per-session SYSTEM input pump.
/// </summary>
internal interface ISecureDesktopInputRelay
{
    bool EnsureConnected();
    bool TrySend(string line);
    void Disconnect();
}

/// <summary>
/// Per-session client for the secure-desktop input pump. The pump is started through the
/// SYSTEM secure-desktop service for either the Winlogon/UAC desktop or the normal Default
/// desktop (used when UIPI blocks a medium-integrity Agent from injecting into an elevated
/// foreground window).
/// </summary>
internal sealed class SecureDesktopInputRelay : ISecureDesktopInputRelay, IDisposable
{
    private readonly object _sync = new();
    private readonly string _authToken = Guid.NewGuid().ToString("N");
    private readonly string _desktopName;
    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private int _sessionId;

    public SecureDesktopInputRelay(string desktopName = "Winlogon")
    {
        _desktopName = string.IsNullOrWhiteSpace(desktopName) ? "Winlogon" : desktopName.Trim();
    }

    public bool EnsureConnected()
    {
        lock (_sync)
            return EnsureConnectedUnlocked();
    }

    public bool TrySend(string line)
    {
        if (string.Equals(_desktopName, "Winlogon", StringComparison.OrdinalIgnoreCase)
            && !LockScreenCaptureState.IsSecurePromptPresent)
        {
            Disconnect();
            return false;
        }

        lock (_sync)
        {
            if (!EnsureConnectedUnlocked())
                return false;

            try
            {
                _writer!.WriteLine(line);
                return true;
            }
            catch
            {
                DisconnectUnlocked();
                return false;
            }
        }
    }

    private bool EnsureConnectedUnlocked()
    {
        var sessionId = Process.GetCurrentProcess().SessionId;
        if (_pipe is { IsConnected: true } && _sessionId == sessionId)
            return true;

        DisconnectUnlocked();
        var pipeName = SecureDesktopInputPump.PipeNameForSession(sessionId, _desktopName);
        if (!SecureDesktopBridge.EnsureInputPump(sessionId, pipeName, _authToken, _desktopName))
            return false;

        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
                pipe.Connect(300);
                var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                writer.WriteLine("AUTH " + _authToken);
                _pipe = pipe;
                _writer = writer;
                _sessionId = sessionId;
                return true;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }

        return false;
    }

    public void Disconnect()
    {
        lock (_sync)
            DisconnectUnlocked();
    }

    public void Dispose() => Disconnect();

    private void DisconnectUnlocked()
    {
        try { _writer?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _writer = null;
        _pipe = null;
        _sessionId = 0;
    }
}
