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
internal sealed class SecureDesktopAwareInputExecutor : IWin32InputExecutor
{
    private readonly Win32SendInputExecutor _fallback = new();
    private readonly SecureDesktopInputRelay _relay = new();

    private static bool SecureDesktopActive => LockScreenCaptureState.IsSecurePromptPresent;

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

    public void SendKeyboard(ushort virtualKeyCode, ushort scanCode, bool isKeyUp, bool isExtendedKey)
    {
        if (SecureDesktopActive
            && _relay.TrySend(
                $"K {virtualKeyCode} {scanCode} {(isKeyUp ? "up" : "down")} {(isExtendedKey ? 1 : 0)}"))
        {
            return;
        }

        _fallback.SendKeyboard(virtualKeyCode, scanCode, isKeyUp, isExtendedKey);
    }

    public void SendUnicode(ushort character)
    {
        if (SecureDesktopActive && _relay.TrySend($"U {character}"))
            return;

        _fallback.SendUnicode(character);
    }

    public void SendMouseAbsolute(int sendInputNormalizedX, int sendInputNormalizedY)
    {
        if (SecureDesktopActive
            && _relay.TrySend($"M {sendInputNormalizedX} {sendInputNormalizedY}"))
        {
            return;
        }

        _fallback.SendMouseAbsolute(sendInputNormalizedX, sendInputNormalizedY);
    }

    public void SendMouseRelative(int deltaX, int deltaY)
    {
        if (SecureDesktopActive && _relay.TrySend($"R {deltaX} {deltaY}"))
            return;

        _fallback.SendMouseRelative(deltaX, deltaY);
    }

    public void SendMouseButton(RemoteMouseButton button, bool isButtonUp, int sendInputNormalizedX, int sendInputNormalizedY)
    {
        if (SecureDesktopActive
            && _relay.TrySend($"B {(int)button} {(isButtonUp ? "up" : "down")} {sendInputNormalizedX} {sendInputNormalizedY}"))
        {
            return;
        }

        _fallback.SendMouseButton(button, isButtonUp, sendInputNormalizedX, sendInputNormalizedY);
    }

    public void SendMouseWheel(int wheelDelta, bool isHorizontal)
    {
        if (SecureDesktopActive && _relay.TrySend($"W {wheelDelta} {(isHorizontal ? 1 : 0)}"))
            return;

        _fallback.SendMouseWheel(wheelDelta, isHorizontal);
    }
}

/// <summary>
/// Per-session client for the secure-desktop input pump. The pump is started through the
/// SYSTEM secure-desktop service only while a UAC prompt is present.
/// </summary>
internal sealed class SecureDesktopInputRelay
{
    private readonly object _sync = new();
    private readonly string _authToken = Guid.NewGuid().ToString("N");
    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private int _sessionId;

    public bool EnsureConnected()
    {
        lock (_sync)
            return EnsureConnectedUnlocked();
    }

    public bool TrySend(string line)
    {
        if (!LockScreenCaptureState.IsSecurePromptPresent)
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
        var pipeName = SecureDesktopInputPump.PipeNameForSession(sessionId);
        if (!SecureDesktopBridge.EnsureInputPump(sessionId, pipeName, _authToken))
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

    private void Disconnect()
    {
        lock (_sync)
            DisconnectUnlocked();
    }

    private void DisconnectUnlocked()
    {
        try { _writer?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _writer = null;
        _pipe = null;
        _sessionId = 0;
    }
}
