using System.Diagnostics;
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
    /// <summary>
    /// Optional UI Automation hook supplied by the Host Agent. The secure LogonUI
    /// window exposes its credential box through UI Automation, which lets the helper
    /// select Password sign-in and fill the field even when the default tile is PIN.
    /// Returns whether the field was filled, plus a diagnostic detail.
    /// </summary>
    public static Func<IntPtr, string, bool, bool, (bool Ok, bool Submitted, string Detail)>?
        PasswordFieldAutomation { get; set; }

    private const uint KeyeventfKeyup = 0x0002;
    private const uint MouseeventfLeftdown = 0x0002;
    private const uint MouseeventfLeftup = 0x0004;
    private const string DiagnosticsPath = @"C:\ProgramData\LeoAccess\unlock-diagnostics.log";

    public static void Unlock(string credential, bool blankPassword)
    {
        var diagnostics = new StringBuilder();
        diagnostics.AppendLine($"{DateTimeOffset.Now:O} begin session={Environment.ProcessId} " +
                              $"screen={GetSystemMetrics(0)}x{GetSystemMetrics(1)}");

        // A LogonUI that has been idle since a failed sign-in can be left showing a
        // blank "Windows sign-in" window with no credential provider. Windows restarts
        // LogonUI automatically, so a SYSTEM helper can reset it before typing.
        ResetHungLogonUi(diagnostics);

        // Step 1: wake the display and dismiss the lock-screen wallpaper. SendInput is
        // delivered to the active input desktop, so this does not need a desktop attach.
        Wake();
        PressEscape();
        Thread.Sleep(350);
        PressSpace();
        Thread.Sleep(1400);
        ClickCenter();
        Thread.Sleep(2200);
        diagnostics.AppendLine(
            $"after-wake input={DescribeInputDesktop()} foreground={DescribeForeground()} locked={IsSessionLocked()}");

        if (!IsSessionLocked())
        {
            diagnostics.AppendLine("unlocked by wake input");
            TryWriteDiagnostics(diagnostics);
            return;
        }

        // Step 2: on Windows 11 the lock screen can remain on Default (LockApp) while the
        // sign-in prompt is created on Winlogon (LogonUI). Try the desktop that actually
        // owns the input first; a fresh thread is used for every desktop because
        // SetThreadDesktop fails after an input queue exists.
        var input = DescribeInputDesktop();
        var first = input.Equals("Winlogon", StringComparison.OrdinalIgnoreCase) ? "Winlogon" : "Default";
        var second = first == "Winlogon" ? "Default" : "Winlogon";

        var found = TryUnlockOnDesktop(first, credential, blankPassword, diagnostics);
        if (!IsSessionLocked())
        {
            diagnostics.AppendLine($"unlocked on {first}");
            TryWriteDiagnostics(diagnostics);
            return;
        }

        diagnostics.AppendLine($"{first} attempt done found-window={found} locked={IsSessionLocked()}");
        var foundSecond = TryUnlockOnDesktop(second, credential, blankPassword, diagnostics);
        diagnostics.AppendLine(
            $"after-enter locked={IsSessionLocked()} found-window={foundSecond} " +
            $"input={DescribeInputDesktop()} foreground={DescribeForeground()}");
        TryWriteDiagnostics(diagnostics);
    }

    private static bool TryUnlockOnDesktop(
        string desktopName, string credential, bool blankPassword, StringBuilder diagnostics)
    {
        var found = false;
        var worker = new Thread(() =>
        {
            IntPtr desktop = IntPtr.Zero;
            try
            {
                desktop = OpenDesktop(desktopName, 0, false,
                    DesktopReadObjects | DesktopWriteObjects | DesktopSwitchDesktop);
                if (desktop == IntPtr.Zero)
                {
                    diagnostics.AppendLine($"open-{desktopName}=failed {Marshal.GetLastWin32Error()}");
                    return;
                }

                var attached = SetThreadDesktop(desktop);
                diagnostics.AppendLine(
                    $"try-{desktopName} desktop={GetThreadDesktopName()} attach={attached} " +
                    $"foreground={DescribeForeground()}");
                if (!attached)
                    return;

                DismissStuckLoaderDialogs(diagnostics);
                found = ActivateCredentialWindow(desktopName, diagnostics, out var targetWindow);
                if (desktopName.Equals("Winlogon", StringComparison.OrdinalIgnoreCase)
                    && targetWindow != IntPtr.Zero)
                {
                    // LogonUI lives on Winlogon but the Windows 11 lock screen may still
                    // be the active input desktop (LockApp on Default). Switch to the
                    // secure sign-in desktop so it becomes visible and receives input.
                    var switched = SwitchDesktop(desktop);
                    diagnostics.AppendLine($"switch-{desktopName}={switched} err={Marshal.GetLastWin32Error()}");
                    if (switched)
                    {
                        // Give Winlogon/LogonUI time to become the visible input
                        // desktop and build its UI Automation tree.
                        Thread.Sleep(1500);
                        found = ActivateCredentialWindow(desktopName, diagnostics, out targetWindow);
                    }
                }

                ClickCenter();
                Thread.Sleep(700);
                diagnostics.AppendLine($"before-type-{desktopName} foreground={DescribeForeground()}");
                var allowAutomation = desktopName.Equals("Winlogon", StringComparison.OrdinalIgnoreCase);
                TypeAndSubmit(credential, blankPassword, diagnostics,
                    allowAutomation: allowAutomation,
                    targetWindow,
                    wholeDesktop: allowAutomation,
                    forcePasswordMode: false);
                Thread.Sleep(1200);

                // A Windows Hello PIN is the default credential tile on many Hosts.
                // Use the currently displayed field first so a keylog-captured PIN
                // works; if it is still locked, switch the sign-in method to Password
                // and try the same stored credential there.
                if (allowAutomation && IsSessionLocked())
                {
                    diagnostics.AppendLine("current sign-in mode failed; retrying with Password mode");
                    found = ActivateCredentialWindow(desktopName, diagnostics, out targetWindow);
                    TypeAndSubmit(credential, blankPassword, diagnostics,
                        allowAutomation: true,
                        targetWindow,
                        wholeDesktop: true,
                        forcePasswordMode: true);
                    Thread.Sleep(1200);
                }

                diagnostics.AppendLine(
                    $"after-type-{desktopName} foreground={DescribeForeground()} locked={IsSessionLocked()}");
            }
            catch (Exception ex)
            {
                diagnostics.AppendLine($"error-{desktopName}: {ex.Message}");
            }
            finally
            {
                if (desktop != IntPtr.Zero)
                {
                    try { CloseDesktop(desktop); } catch { }
                }
            }
        })
        {
            IsBackground = true,
            Name = "LeoAccess.SecureType-" + desktopName
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        if (!worker.Join(TimeSpan.FromSeconds(8)))
            diagnostics.AppendLine($"thread-{desktopName}=timeout");
        return found;
    }

    private static void TypeAndSubmit(
        string credential,
        bool blankPassword,
        StringBuilder diagnostics,
        bool allowAutomation = false,
        IntPtr targetWindow = default,
        bool wholeDesktop = false,
        bool forcePasswordMode = false)
    {
        if (blankPassword)
        {
            PressEnter();
            return;
        }

        if (allowAutomation && PasswordFieldAutomation is not null)
        {
            try
            {
                var (ok, submitted, detail) =
                    PasswordFieldAutomation(targetWindow, credential, wholeDesktop, forcePasswordMode);
                diagnostics.AppendLine("uia=" + detail);
                if (submitted)
                {
                    Thread.Sleep(500);
                    return;
                }

                if (ok)
                {
                    // The automation cleared and filled the credential box through
                    // UI Automation. Submit with a real Enter key; typing again would
                    // append a second copy of the password.
                    Thread.Sleep(200);
                    PressEnter();
                    return;
                }
            }
            catch (Exception ex)
            {
                diagnostics.AppendLine("uia-error=" + ex.GetType().Name + ": " + ex.Message);
            }
        }

        ClearFocusedField();
        Thread.Sleep(120);
        var typed = TypeText(credential);
        diagnostics.AppendLine($"typed={typed}/{credential.Length}");
        Thread.Sleep(350);
        PressEnter();
    }

    /// <summary>
    /// LogonUI can be left blank after a credential-provider timeout ("Sign in has
    /// timed out"). Windows starts a fresh LogonUI when the old one exits, which
    /// restores the password field. This runs in the SYSTEM secure-desktop child.
    /// </summary>
    private static void ResetHungLogonUi(StringBuilder diagnostics)
    {
        try
        {
            // A disconnected console session (tsdiscon) leaves no LogonUI and no
            // input desktop. Reconnect it to the console before looking for the
            // credential provider.
            if (!AnyProcessNamed("LogonUI"))
            {
                try
                {
                    var sessionId = Process.GetCurrentProcess().SessionId;
                    using var reconnect = Process.Start(new ProcessStartInfo("tscon.exe", $"{sessionId} /dest:console")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    reconnect?.WaitForExit(5000);
                    diagnostics.AppendLine($"reconnect-console session={sessionId} exit={reconnect?.ExitCode}");
                    Thread.Sleep(2500);
                }
                catch (Exception ex)
                {
                    diagnostics.AppendLine("reconnect-console-error: " + ex.Message);
                }
            }

            var killed = 0;
            foreach (var process in Process.GetProcessesByName("LogonUI"))
            {
                try
                {
                    process.Kill();
                    killed++;
                    diagnostics.AppendLine($"reset-logonui pid={process.Id}");
                }
                catch (Exception ex)
                {
                    diagnostics.AppendLine($"reset-logonui-pid-{process.Id}-error: {ex.Message}");
                }
                finally
                {
                    process.Dispose();
                }
            }

            if (killed > 0)
                Thread.Sleep(2500);

            // Older service children (keylogger/input pump) can be stuck in a CSRSS
            // hard-error dialog and keep recreating it. Kill stale helper processes
            // in this session; the service starts a fresh keylogger automatically.
            var currentSession = Process.GetCurrentProcess().SessionId;
            foreach (var process in Process.GetProcessesByName("LeoAccess.Host.Agent"))
            {
                try
                {
                    if (process.Id == Environment.ProcessId || process.SessionId != currentSession)
                        continue;
                    process.Kill();
                    diagnostics.AppendLine($"killed-stale-helper pid={process.Id}");
                }
                catch { }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            diagnostics.AppendLine("reset-logonui-error: " + ex.Message);
        }
    }

    /// <summary>
    /// A failed single-file helper can leave a CSRSS hard-error dialog on the secure
    /// desktop. That dialog sits above LogonUI and hides the password field from UI
    /// Automation, so close it before looking for the credential window.
    /// </summary>
    private static void DismissStuckLoaderDialogs(StringBuilder diagnostics)
    {
        try
        {
            // Closing one CSRSS hard-error can reveal another queued dialog for an
            // older crashed helper process. Drain them before touching LogonUI.
            var emptyPasses = 0;
            var totalDismissed = 0;
            for (var pass = 0; pass < 2000; pass++)
            {
                var dismissed = 0;
                EnumWindows((window, _) =>
                {
                    var className = new StringBuilder(256);
                    if (GetClassName(window, className, className.Capacity) <= 0
                        || !className.ToString().Equals("#32770", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    var title = new StringBuilder(512);
                    if (GetWindowText(window, title, title.Capacity) <= 0)
                        return true;

                    var text = title.ToString();
                    if (!text.Contains("Application Error", StringComparison.OrdinalIgnoreCase)
                        && !text.Contains("Microsoft Zaccess", StringComparison.OrdinalIgnoreCase)
                        && !text.Contains("unable to start correctly", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    // Press the dialog's OK button directly. Posting WM_CLOSE to the
                    // dialog itself (or WM_COMMAND without the button notification)
                    // can leave the CSRSS hard-error pending, which makes the dialog
                    // reappear immediately with a new HWND for the same process.
                    var okButton = GetDlgItem(window, 2);
                    if (okButton != IntPtr.Zero)
                    {
                        SendMessage(okButton, 0x00F5 /* BM_CLICK */, IntPtr.Zero, IntPtr.Zero);
                    }
                    else
                    {
                        // Some CSRSS hard-error dialogs are task dialogs without a
                        // standard IDOK child. Bring the dialog forward and press
                        // Enter on the secure desktop as a fallback.
                        SetForegroundWindow(window);
                        PostMessage(window, 0x0111, (IntPtr)1, IntPtr.Zero);
                        PressEnter();
                    }
                    PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero);
                    if (pass < 5 || pass % 100 == 0)
                    {
                        diagnostics.AppendLine(
                            $"dismissed-stuck-loader-dialog pass={pass} hwnd=0x{window.ToInt64():X} ok=0x{okButton.ToInt64():X} title='{text}'");
                    }
                    dismissed++;
                    return true;
                }, IntPtr.Zero);

                if (dismissed == 0)
                {
                    emptyPasses++;
                    if (emptyPasses >= 3)
                        break;
                }
                else
                {
                    emptyPasses = 0;
                    totalDismissed += dismissed;
                }

                Thread.Sleep(10);
            }

            diagnostics.AppendLine($"dismissed-stuck-loader-dialogs total={totalDismissed}");
        }
        catch (Exception ex)
        {
            diagnostics.AppendLine("dismiss-stuck-loader-dialog-error: " + ex.Message);
        }
    }

    private static bool ActivateCredentialWindow(
        string desktopName, StringBuilder diagnostics, out IntPtr targetHandle)
    {
        targetHandle = IntPtr.Zero;
        try
        {
            var screenWidth = Math.Max(1, GetSystemMetrics(0));
            var screenHeight = Math.Max(1, GetSystemMetrics(1));
            var visible = new List<(IntPtr Handle, string Class, string Process, string Title)>();
            var candidates = new List<(IntPtr Handle, string Class, string Process, string Title)>();
            EnumWindows((window, _) =>
            {
                try
                {
                    var className = new StringBuilder(256);
                    GetClassName(window, className, className.Capacity);
                    var title = new StringBuilder(256);
                    GetWindowText(window, title, title.Capacity);
                    GetWindowThreadProcessId(window, out var processId);
                    var processName = "?";
                    try { processName = System.Diagnostics.Process.GetProcessById((int)processId).ProcessName; }
                    catch { }
                    var text = className.ToString();
                    if (!IsWindowVisible(window))
                        return true;

                    GetWindowRect(window, out var rect);
                    var width = rect.Right - rect.Left;
                    var height = rect.Bottom - rect.Top;
                    var fullScreen = width >= screenWidth * 0.9 && height >= screenHeight * 0.9;
                    visible.Add((window, text, processName, title.ToString()));

                    // LockApp is a UWP CoreWindow; Process.GetProcessById can fail
                    // for the secure session, so a full-screen CoreWindow on the lock
                    // desktop is the credential surface even when the name is "?".
                    if (processName.Equals("LockApp", StringComparison.OrdinalIgnoreCase)
                        || processName.Equals("LogonUI", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("Credential", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("LogonUI", StringComparison.OrdinalIgnoreCase)
                        || (fullScreen && text.Contains("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)))
                    {
                        candidates.Add((window, text, processName, title.ToString()));
                    }
                }
                catch
                {
                    // Keep enumerating.
                }
                return true;
            }, IntPtr.Zero);

            diagnostics.AppendLine(
                $"{desktopName}-windows={visible.Count}: " +
                string.Join("; ", visible.Take(10).Select(c =>
                    $"0x{c.Handle.ToInt64():X} {c.Process}/{c.Class} '{c.Title}'")));
            diagnostics.AppendLine(
                $"{desktopName}-credential-windows=" +
                (candidates.Count == 0
                    ? "none"
                    : string.Join("; ", candidates.Select(c =>
                        $"0x{c.Handle.ToInt64():X} {c.Process}/{c.Class} '{c.Title}'"))));

            var target = candidates.FirstOrDefault(c =>
                c.Process.Equals("LogonUI", StringComparison.OrdinalIgnoreCase));
            if (target.Handle == IntPtr.Zero)
                target = candidates.FirstOrDefault(c =>
                    c.Process.Equals("LockApp", StringComparison.OrdinalIgnoreCase));
            if (target.Handle == IntPtr.Zero)
                target = candidates.FirstOrDefault();

            if (target.Handle == IntPtr.Zero)
                return false;
            targetHandle = target.Handle;

            ShowWindow(target.Handle, 9);
            var foreground = GetForegroundWindow();
            var foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out _);
            var targetThread = GetWindowThreadProcessId(target.Handle, out _);
            var attached = false;
            if (foregroundThread != 0 && targetThread != 0 && foregroundThread != targetThread)
                attached = AttachThreadInput(foregroundThread, targetThread, true);
            try
            {
                var ok = SetForegroundWindow(target.Handle);
                SetFocus(target.Handle);
                diagnostics.AppendLine(
                    $"activate-{desktopName}=0x{target.Handle.ToInt64():X} ok={ok} " +
                    $"focus={DescribeForeground()} attached={attached}");
            }
            finally
            {
                if (attached)
                    AttachThreadInput(foregroundThread, targetThread, false);
            }
            return true;
        }
        catch (Exception ex)
        {
            diagnostics.AppendLine($"activate-{desktopName} error: {ex.Message}");
            return false;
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

    private static void ClearFocusedField()
    {
        var ctrlScan = (ushort)MapVirtualKey(0x11, 0);
        var aScan = (ushort)MapVirtualKey(0x41, 0);
        var deleteScan = (ushort)MapVirtualKey(0x2E, 0);
        SendKey(0x11, ctrlScan, 0);
        SendKey(0x41, aScan, 0);
        SendKey(0x41, aScan, KeyeventfKeyup);
        SendKey(0x11, ctrlScan, KeyeventfKeyup);
        SendKey(0x2E, deleteScan, 0);
        SendKey(0x2E, deleteScan, KeyeventfKeyup);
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

    private static void PressEscape() => PressVirtualKey(0x1B);

    private static void PressSpace() => PressVirtualKey(0x20);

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

    private static string DescribeInputDesktop()
    {
        var desktop = OpenInputDesktop(0, false, DesktopReadObjects | DesktopWriteObjects);
        if (desktop == IntPtr.Zero)
            return "none";
        try
        {
            var buffer = new StringBuilder(256);
            return GetUserObjectInformation(desktop, 2, buffer, buffer.Capacity * sizeof(char), out _)
                ? buffer.ToString()
                : "unknown";
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    private static bool IsSessionLocked()
    {
        var buffer = IntPtr.Zero;
        try
        {
            var sessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            if (WTSQuerySessionInformation(IntPtr.Zero, sessionId, 25, out buffer, out var bytes)
                && buffer != IntPtr.Zero
                && bytes >= 20)
            {
                // WTSINFOEX: Level (4 + 4 padding), SessionId, SessionState, SessionFlags.
                // WTS_SESSIONSTATE_LOCK is 0; WTS_SESSIONSTATE_UNLOCK is 1.
                return Marshal.ReadInt32(buffer, 16) == 0;
            }
        }
        catch
        {
            // Fall back to the input desktop name.
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                WTSFreeMemory(buffer);
        }

        var name = DescribeInputDesktop();
        return name.Equals("Winlogon", StringComparison.OrdinalIgnoreCase)
               || name.Equals("Screen-saver", StringComparison.OrdinalIgnoreCase);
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

    private static bool AnyProcessNamed(string processName)
    {
        foreach (var process in Process.GetProcessesByName(processName))
        {
            try
            {
                return true;
            }
            finally
            {
                process.Dispose();
            }
        }

        return false;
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

    private const uint DesktopReadObjects = 0x0001;
    private const uint DesktopWriteObjects = 0x0080;
    private const uint DesktopSwitchDesktop = 0x0100;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenDesktop(string desktop, uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SwitchDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr desktop);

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

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDlgItem(IntPtr dialog, int id);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
