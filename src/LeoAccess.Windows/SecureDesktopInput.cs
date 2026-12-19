using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace LeoAccess.Windows;

/// <summary>
/// Types a Windows password/PIN into the desktop the calling process is attached to.
/// The SYSTEM helper spawns this on the active input desktop: on Windows 11 the lock screen
/// (LockApp) lives on the Default desktop, while classic secure sign-in lives on Winlogon.
/// Virtual-key events with the correct shift state are used instead of Unicode injection
/// because the LockApp password field ignores KEYEVENTF_UNICODE.
/// </summary>
[SupportedOSPlatform("windows")]
public static class SecureDesktopInput
{
    private const uint KeyeventfKeyup = 0x0002;
    private const uint MouseeventfLeftdown = 0x0002;
    private const uint MouseeventfLeftup = 0x0004;
    private const string DiagnosticsPath = @"C:\ProgramData\LeoAccess\unlock-diagnostics.log";

    public static void Unlock(string credential, bool blankPassword)
    {
        var diagnostics = new StringBuilder();
        try
        {
            diagnostics.AppendLine($"{DateTimeOffset.Now:O} desktop={GetThreadDesktopName()} screen={GetSystemMetrics(0)}x{GetSystemMetrics(1)}");
            Wake();
            ClickCenter();
            Thread.Sleep(1200);
            ClickCenter();
            Thread.Sleep(600);
            diagnostics.AppendLine($"foreground={DescribeForeground()}");

            if (blankPassword)
            {
                PressEnter();
            }
            else
            {
                var typed = TypeText(credential);
                diagnostics.AppendLine($"typed={typed}/{credential.Length}");
                Thread.Sleep(350);
                PressEnter();
            }

            Thread.Sleep(1400);
            diagnostics.AppendLine($"after-enter foreground={DescribeForeground()}");
        }
        catch (Exception ex)
        {
            diagnostics.AppendLine("error: " + ex);
            throw;
        }
        finally
        {
            TryWriteDiagnostics(diagnostics);
        }
    }

    private static void Wake()
    {
        try
        {
            SetThreadExecutionState(0x80000000 | 0x00000002);
            var width = Math.Max(1, GetSystemMetrics(0));
            var height = Math.Max(1, GetSystemMetrics(1));
            SetCursorPos(width / 2, height / 2);
            mouse_event(0x0001, 24, 0, 0, UIntPtr.Zero);
            Thread.Sleep(120);
            mouse_event(0x0001, unchecked((uint)-24), 0, 0, UIntPtr.Zero);
            Thread.Sleep(700);
        }
        catch
        {
            // Best effort.
        }
    }

    private static void ClickCenter()
    {
        try
        {
            var width = Math.Max(1, GetSystemMetrics(0));
            var height = Math.Max(1, GetSystemMetrics(1));
            SetCursorPos(width / 2, height / 2);
            Thread.Sleep(150);
            mouse_event(MouseeventfLeftdown, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(80);
            mouse_event(MouseeventfLeftup, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(400);
        }
        catch
        {
            // Best effort.
        }
    }

    private static int TypeText(string text)
    {
        var typed = 0;
        var layout = GetKeyboardLayout(0);
        foreach (var character in text)
        {
            var keyScan = VkKeyScanEx(character, layout);
            if (keyScan == -1)
                continue;

            var virtualKey = (ushort)(keyScan & 0xFF);
            var shiftState = (keyScan >> 8) & 0xFF;
            var shift = (shiftState & 1) != 0;
            var ctrl = (shiftState & 2) != 0;
            var alt = (shiftState & 4) != 0;
            var scan = (ushort)MapVirtualKey(virtualKey, 0);

            if (shift) SendKey(0x10, 0, 0);
            if (ctrl) SendKey(0x11, 0, 0);
            if (alt) SendKey(0x12, 0, 0);

            SendKey(virtualKey, scan, 0);
            SendKey(virtualKey, scan, KeyeventfKeyup);

            if (alt) SendKey(0x12, 0, KeyeventfKeyup);
            if (ctrl) SendKey(0x11, 0, KeyeventfKeyup);
            if (shift) SendKey(0x10, 0, KeyeventfKeyup);

            typed++;
            Thread.Sleep(70);
        }

        return typed;
    }

    private static void PressEnter() => PressVirtualKey(0x0D);

    private static void PressVirtualKey(ushort vk)
    {
        var scan = (ushort)MapVirtualKey(vk, 0);
        SendKey(vk, scan, 0);
        SendKey(vk, scan, KeyeventfKeyup);
    }

    private static void SendKey(ushort vk, ushort scan, uint flags)
    {
        var input = new Input
        {
            Type = 1,
            Data = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = vk,
                    ScanCode = scan,
                    Flags = flags
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<Input>());
    }

    private static string GetThreadDesktopName()
    {
        try
        {
            var desktop = GetThreadDesktop(GetCurrentThreadId());
            if (desktop == IntPtr.Zero)
                return "unknown";
            var buffer = new StringBuilder(256);
            return GetUserObjectInformation(desktop, 2, buffer, buffer.Capacity * sizeof(char), out _)
                ? buffer.ToString()
                : "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    private static string DescribeForeground()
    {
        try
        {
            var window = GetForegroundWindow();
            if (window == IntPtr.Zero)
                return "none";
            var className = new StringBuilder(256);
            GetClassName(window, className, className.Capacity);
            GetWindowThreadProcessId(window, out var processId);
            return $"0x{window.ToInt64():X} class={className} pid={processId}";
        }
        catch
        {
            return "unknown";
        }
    }

    private static void TryWriteDiagnostics(StringBuilder text)
    {
        try
        {
            var directory = Path.GetDirectoryName(DiagnosticsPath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
            File.AppendAllText(DiagnosticsPath, text.ToString() + Environment.NewLine);
        }
        catch
        {
            // Diagnostics must never break the unlock path.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint threadId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanEx(char character, IntPtr keyboardLayout);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint threadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder info, int length, out int needed);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
