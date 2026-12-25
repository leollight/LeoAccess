using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace LeoAccess.Windows;

/// <summary>
/// Single source of truth for parsing, validating, formatting, and matching control-mode and
/// emergency-release keyboard shortcuts across both Controller and Host Agent.
/// </summary>
public static class ControlShortcutParser
{
    public const string DefaultControlShortcut = "Alt+X";

    public const int VkShift = 0x10;
    public const int VkControl = 0x11;
    public const int VkMenu = 0x12;
    public const int VkLShift = 0xA0;
    public const int VkRShift = 0xA1;
    public const int VkLControl = 0xA2;
    public const int VkRControl = 0xA3;
    public const int VkLMenu = 0xA4;
    public const int VkRMenu = 0xA5;
    public const int VkEscape = 0x1B;
    public const int VkX = 0x58;

    public readonly record struct ParsedShortcut(int VirtualKey, bool Alt, bool Ctrl, bool Shift);

    public static bool TryValidate(string? shortcut, out string normalized, out string error)
    {
        normalized = (shortcut ?? string.Empty).Trim();
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(normalized))
        {
            error = "Press a key combination to record a shortcut.";
            return false;
        }

        if (!TryParse(normalized, out _))
        {
            error = "Use at most one modifier (Ctrl, Alt or Shift) plus one key. A shortcut may contain no more than two keys.";
            return false;
        }

        return true;
    }

    public static bool TryFormat(
        int virtualKey,
        bool alt,
        bool ctrl,
        bool shift,
        out string shortcut,
        out string error)
    {
        shortcut = string.Empty;
        error = string.Empty;
        if (virtualKey is <= 0 or > 0xFE)
        {
            error = "Press a normal key while holding Ctrl, Alt or Shift.";
            return false;
        }

        if (!TryGetKeyToken(virtualKey, out var keyToken))
        {
            error = "That key is not supported for the control-mode shortcut.";
            return false;
        }

        if ((alt ? 1 : 0) + (ctrl ? 1 : 0) + (shift ? 1 : 0) > 1)
        {
            error = "Use only one modifier (Ctrl, Alt or Shift) with one key.";
            return false;
        }

        if (!alt && !ctrl && !shift && !IsStandaloneSupportedKey(virtualKey))
        {
            error = "Hold Ctrl, Alt or Shift and press a key.";
            return false;
        }

        var parts = new List<string>(2);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        parts.Add(keyToken);
        shortcut = string.Join("+", parts);
        return true;
    }

    public static bool TryParse(string? shortcut, out ParsedShortcut parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(shortcut))
            return false;

        var parts = shortcut.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Length > 2)
            return false;

        bool alt = false, ctrl = false, shift = false;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToUpperInvariant())
            {
                case "ALT":
                    alt = true;
                    break;
                case "CTRL":
                case "CONTROL":
                    ctrl = true;
                    break;
                case "SHIFT":
                    shift = true;
                    break;
                default:
                    return false;
            }
        }

        if ((alt ? 1 : 0) + (ctrl ? 1 : 0) + (shift ? 1 : 0) > 1)
            return false;

        if (!TryParseKeyToken(parts[^1], out var vk))
            return false;

        if (!alt && !ctrl && !shift && !IsStandaloneSupportedKey(vk))
            return false;

        parsed = new ParsedShortcut(vk, alt, ctrl, shift);
        return true;
    }

    public static bool Matches(string? shortcut, int virtualKey, bool alt, bool ctrl, bool shift) =>
        TryParse(shortcut, out var parsed)
        && virtualKey == parsed.VirtualKey
        && alt == parsed.Alt
        && ctrl == parsed.Ctrl
        && shift == parsed.Shift;

    public static bool IsAltKey(int vk) => vk is VkMenu or VkLMenu or VkRMenu;
    public static bool IsCtrlKey(int vk) => vk is VkControl or VkLControl or VkRControl;
    public static bool IsShiftKey(int vk) => vk is VkShift or VkLShift or VkRShift;

    public static bool TryParseKeyToken(string token, out int vk)
    {
        vk = 0;
        var key = token.Trim().ToUpperInvariant();
        if (key.Length == 1 && key[0] is >= 'A' and <= 'Z')
        {
            vk = key[0];
            return true;
        }

        if (key.Length == 1 && key[0] is >= '0' and <= '9')
        {
            vk = key[0];
            return true;
        }

        vk = key switch
        {
            "BACKSPACE" or "BACK" => 0x08,
            "TAB" => 0x09,
            "ENTER" or "RETURN" => 0x0D,
            "PAUSE" => 0x13,
            "ESC" or "ESCAPE" => 0x1B,
            "SPACE" => 0x20,
            "PAGEUP" or "PGUP" => 0x21,
            "PAGEDOWN" or "PGDN" => 0x22,
            "END" => 0x23,
            "HOME" => 0x24,
            "LEFT" => 0x25,
            "UP" => 0x26,
            "RIGHT" => 0x27,
            "DOWN" => 0x28,
            "INSERT" or "INS" => 0x2D,
            "DELETE" or "DEL" => 0x2E,
            _ => 0
        };

        if (vk != 0)
            return true;

        if (key.StartsWith('F') && int.TryParse(key[1..], out var f) && f is >= 1 and <= 24)
        {
            vk = 0x70 + (f - 1);
            return true;
        }

        return false;
    }

    public static bool TryGetKeyToken(int vk, out string token)
    {
        token = string.Empty;
        if (vk is >= 0x41 and <= 0x5A)
        {
            token = ((char)vk).ToString();
            return true;
        }

        if (vk is >= 0x30 and <= 0x39)
        {
            token = ((char)vk).ToString();
            return true;
        }

        token = vk switch
        {
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x13 => "Pause",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2D => "Insert",
            0x2E => "Delete",
            >= 0x70 and <= 0x87 => $"F{vk - 0x70 + 1}",
            _ => string.Empty
        };
        return token.Length > 0;
    }

    public static bool IsStandaloneSupportedKey(int vk) =>
        vk is 0x1B or 0x13 or (>= 0x70 and <= 0x87);
}

/// <summary>
/// Per-user local Windows named-event channel for out-of-band emergency release of Exclusive
/// Control. Works independently of SignalR, the backend, and the Controller UI thread so a
/// loopback or local Host Agent immediately releases all mouse/keyboard hooks in under 1 ms.
/// </summary>
[SupportedOSPlatform("windows")]
public static class EmergencyReleaseSignal
{
    public const string DefaultEventName = @"Local\LeoAccess.ExclusiveControl.EmergencyRelease.v1";

    public static bool Trigger(string? eventName = null)
    {
        var name = string.IsNullOrWhiteSpace(eventName) ? DefaultEventName : eventName.Trim();
        try
        {
            var handle = CreateEvent(name);
            handle.Set();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(150).ConfigureAwait(false);
                    handle.Reset();
                }
                catch
                {
                }
                finally
                {
                    handle.Dispose();
                }
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static IDisposable StartListener(Action onTriggered, string? eventName = null)
    {
        ArgumentNullException.ThrowIfNull(onTriggered);
        var name = string.IsNullOrWhiteSpace(eventName) ? DefaultEventName : eventName.Trim();
        return new Listener(name, onTriggered);
    }

    /// <summary>
    /// Creates the named event with an explicit DACL. The elevated Agent and the unelevated
    /// Controller run under the same user SID, so both can signal the event across elevation;
    /// SYSTEM and Administrators retain full control for service/repair scenarios. Granting
    /// Authenticated Users modify/synchronize keeps the fail-safe release usable even when the
    /// two processes run in different logon sessions.
    /// </summary>
    private static EventWaitHandle CreateEvent(string name)
    {
        if (!OperatingSystem.IsWindows())
            return new EventWaitHandle(initialState: false, EventResetMode.ManualReset, name);

        var security = new EventWaitHandleSecurity();
        var currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is not null)
        {
            security.AddAccessRule(new EventWaitHandleAccessRule(
                currentUser,
                EventWaitHandleRights.FullControl,
                AccessControlType.Allow));
        }

        security.AddAccessRule(new EventWaitHandleAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            EventWaitHandleRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new EventWaitHandleAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            EventWaitHandleRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new EventWaitHandleAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
            AccessControlType.Allow));

        try
        {
            return EventWaitHandleAcl.Create(
                initialState: false,
                EventResetMode.ManualReset,
                name,
                out _,
                security);
        }
        catch (UnauthorizedAccessException)
        {
            // The event already exists under a different owner. Authenticated Users were
            // granted Modify/Synchronize above, so reopen with exactly those rights instead of
            // requesting full control.
            return EventWaitHandleAcl.OpenExisting(
                name,
                EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize);
        }
    }

    private sealed class Listener : IDisposable
    {
        private readonly EventWaitHandle _signalEvent;
        private readonly ManualResetEvent _stopEvent = new(false);
        private readonly Thread _thread;
        private int _disposed;

        public Listener(string eventName, Action onTriggered)
        {
            _signalEvent = CreateEvent(eventName);
            _thread = new Thread(() =>
            {
                var handles = new WaitHandle[] { _stopEvent, _signalEvent };
                while (Volatile.Read(ref _disposed) == 0)
                {
                    try
                    {
                        var index = WaitHandle.WaitAny(handles);
                        if (index == 0)
                            break;

                        if (index == 1)
                        {
                            try
                            {
                                onTriggered();
                            }
                            catch
                            {
                                // Never let listener callback crash the emergency-release thread.
                            }

                            // Debounce a single manual-reset pulse while still remaining immediately stoppable.
                            if (_stopEvent.WaitOne(200))
                                break;
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch
                    {
                        if (_stopEvent.WaitOne(100))
                            break;
                    }
                }
            })
            {
                IsBackground = true,
                Name = "LeoAccess.EmergencyReleaseListener"
            };
            _thread.Start();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { _stopEvent.Set(); } catch { }
            try { _thread.Join(TimeSpan.FromSeconds(1)); } catch { }
            try { _signalEvent.Dispose(); } catch { }
            try { _stopEvent.Dispose(); } catch { }
        }
    }
}
