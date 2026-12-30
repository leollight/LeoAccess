using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using LeoAccess.Contracts.Devices;
using LeoAccess.Host.Agent;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class KeyloggerCaptureTests
{
    [Fact]
    public async Task Keylogger_CapturesPasswordBoxes_CustomCredentialFields_AndIgnoresNormalText()
    {
        await RunOnStaAsync(async () =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-keylog-{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            var log = new AgentLogger();
            var entries = new ConcurrentQueue<KeylogEntryDto>();
            using var keylogger = new Keylogger(
                batch =>
                {
                    foreach (var entry in batch)
                        entries.Enqueue(entry);
                    return Task.FromResult(true);
                },
                log);

            var password = new PasswordBox { Width = 300, Height = 30 };
            var normal = new TextBox { Width = 300, Height = 30 };
            var custom = new TextBox { Width = 300, Height = 30 };
            AutomationProperties.SetName(custom, "Password");
            var displayedAccount = new TextBlock { Text = "user@gmail.com" };

            var window = new Window
            {
                Title = "Leo Access Keylogger Test Sign In",
                Width = 420,
                Height = 260,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 80,
                Top = 80,
                Content = new StackPanel
                {
                    Margin = new Thickness(20),
                    Children =
                    {
                        displayedAccount,
                        new TextBlock { Text = "Password" },
                        password,
                        new TextBlock { Text = "Normal text" },
                        normal,
                        new TextBlock { Text = "Custom credential field" },
                        custom
                    }
                }
            };

            try
            {
                window.Topmost = true;
                window.Show();
                window.Activate();
                ForceForeground(new WindowInteropHelper(window).Handle);
                keylogger.Start();

                await FocusAndTypeAsync(password, "Secret123\n");
                Assert.Equal("Secret123", password.Password);
                await WaitUntilAsync(() => entries.Any(e => e.Text.Contains("Secret123", StringComparison.Ordinal)), TimeSpan.FromSeconds(40));

                var captured = entries.Single(e => e.Text.Contains("Secret123", StringComparison.Ordinal));
                Assert.Contains("\"p\":\"Secret123\"", captured.Text, StringComparison.Ordinal);
                Assert.Contains("Keylogger Test", captured.WindowTitle, StringComparison.OrdinalIgnoreCase);
                // Password-only sign-in pages show the account as page text; that account must
                // still be attached to the captured attempt.
                Assert.Contains("\"u\":\"user@gmail.com\"", captured.Text, StringComparison.Ordinal);

                // A second password attempt on the same field must produce a second row,
                // not merge into or replace the first one.
                password.Clear();
                await FocusAndTypeAsync(password, "Retry456\n");
                Assert.Equal("Retry456", password.Password);
                await WaitUntilAsync(
                    () => entries.Any(e => e.Text.Contains("Retry456", StringComparison.Ordinal)),
                    TimeSpan.FromSeconds(40));
                var retry = entries.Single(e => e.Text.Contains("Retry456", StringComparison.Ordinal));
                Assert.NotEqual(captured.Id, retry.Id);
                Assert.Contains("\"u\":\"user@gmail.com\"", retry.Text, StringComparison.Ordinal);
                Assert.Equal(
                    2,
                    entries.Count(e => e.Text.Contains("\"p\":\"Secret123\"", StringComparison.Ordinal)
                        || e.Text.Contains("\"p\":\"Retry456\"", StringComparison.Ordinal)));

                // A normal text field must never be captured.
                var beforeNormal = entries.Count;
                await FocusAndTypeAsync(normal, "NotASecret\n");
                await Task.Delay(TimeSpan.FromMilliseconds(900));
                Assert.Equal(beforeNormal, entries.Count);

                // Custom credential controls that hide UIA IsPassword are detected from
                // their accessibility name / sign-in window context.
                await FocusAndTypeAsync(custom, "FallbackPass\n");
                Assert.Equal("FallbackPass", custom.Text);
                var focusedCustom = AutomationElement.FocusedElement;
                Assert.NotNull(focusedCustom);
                Assert.Equal("Password", focusedCustom.Current.Name);
                await WaitUntilAsync(() => entries.Any(e => e.Text.Contains("FallbackPass", StringComparison.Ordinal)), TimeSpan.FromSeconds(40));
            }
            finally
            {
                window.Close();
                try { Directory.Delete(temp, recursive: true); } catch { }
            }
        });
    }

    [Fact]
    public void ExtractAccountText_RecoversDisplayedEmailAndPhoneFromPasswordOnlyPages()
    {
        Assert.Equal("user@gmail.com", Keylogger.ExtractAccountText("Continue as user@gmail.com"));
        Assert.Equal("first.last+tag@outlook.com", Keylogger.ExtractAccountText("first.last+tag@outlook.com"));
        Assert.Equal("+1 (555) 123-4567", Keylogger.ExtractAccountText("+1 (555) 123-4567"));
        Assert.Null(Keylogger.ExtractAccountText("Enter your password"));
        Assert.Null(Keylogger.ExtractAccountText("Continue"));
        Assert.Null(Keylogger.ExtractAccountText("Welcome to Gmail"));
        Assert.Equal("John", Keylogger.ExtractAccountText("Hi John"));
    }

    [Fact]
    public void KeylogSpool_RoundTripsUnsentRecordsAcrossKeyloggerRestarts()
    {
        var path = Path.Combine(Path.GetTempPath(), $"leoaccess-keylog-spool-{Guid.NewGuid():N}.jsonl");
        try
        {
            var first = new KeylogEntryDto(
                DateTimeOffset.UtcNow.AddMinutes(-1),
                "{\"u\":\"a@b.com\",\"p\":\"first\"}",
                "example.com",
                Guid.NewGuid());
            var second = new KeylogEntryDto(
                DateTimeOffset.UtcNow,
                "{\"u\":\"a@b.com\",\"p\":\"second\"}",
                "example.com",
                Guid.NewGuid());

            var writer = new KeylogSpool(path);
            writer.Save(new[] { first, second });

            var reader = new KeylogSpool(path);
            var restored = reader.Load();
            Assert.Equal(2, restored.Count);
            Assert.Equal(first.Id, restored[0].Id);
            Assert.Equal(second.Id, restored[1].Id);
            Assert.Equal(second.Text, restored[1].Text);

            reader.Save(Array.Empty<KeylogEntryDto>());
            Assert.False(File.Exists(path));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public async Task Keylogger_SpoolsWhileUploadFails_AndSendsOnTheNextConnection()
    {
        var path = Path.Combine(Path.GetTempPath(), $"leoaccess-keylog-offline-{Guid.NewGuid():N}.jsonl");
        try
        {
            var log = new AgentLogger();
            using (var offline = new Keylogger(_ => Task.FromResult(false), log, path))
            {
                offline.Start();
                await offline.RecordExternalAsync("OfflinePass#1", "gmail.com");
            }

            Assert.True(File.Exists(path), "Offline capture was not written to the durable spool.");

            var recovered = new ConcurrentQueue<KeylogEntryDto>();
            using (var online = new Keylogger(
                       batch =>
                       {
                           foreach (var entry in batch)
                               recovered.Enqueue(entry);
                           return Task.FromResult(true);
                       },
                       log,
                       path))
            {
                online.Start();
                await online.FlushNowAsync();
                await WaitUntilAsync(
                    () => recovered.Any(entry => entry.Text.Contains("OfflinePass#1", StringComparison.Ordinal)),
                    TimeSpan.FromSeconds(10));
            }

            var entry = Assert.Single(recovered);
            Assert.Equal("gmail.com", entry.WindowTitle);
            Assert.NotEqual(Guid.Empty, entry.Id);
            Assert.False(File.Exists(path), "The spool should be cleared after a successful reconnect upload.");
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public async Task Keylogger_SendsTheEntireOfflineSpoolInAcknowledgedChunks()
    {
        var path = Path.Combine(Path.GetTempPath(), $"leoaccess-keylog-chunks-{Guid.NewGuid():N}.jsonl");
        try
        {
            var spooled = Enumerable.Range(0, 600)
                .Select(index => new KeylogEntryDto(
                    DateTimeOffset.UtcNow.AddSeconds(index),
                    $"{{\"u\":\"chunk@gmail.com\",\"p\":\"ChunkPass{index}\"}}",
                    "gmail.com",
                    Guid.NewGuid()))
                .ToArray();
            new KeylogSpool(path).Save(spooled);

            var received = new ConcurrentQueue<KeylogEntryDto>();
            var batches = 0;
            var log = new AgentLogger();
            using (var keylogger = new Keylogger(
                       batch =>
                       {
                           Interlocked.Increment(ref batches);
                           foreach (var entry in batch)
                               received.Enqueue(entry);
                           return Task.FromResult(true);
                       },
                       log,
                       path))
            {
                keylogger.Start();
                await keylogger.FlushNowAsync();
                await WaitUntilAsync(() => received.Count == spooled.Length, TimeSpan.FromSeconds(15));
            }

            Assert.Equal(spooled.Length, received.Count);
            Assert.InRange(batches, 2, 3);
            Assert.False(File.Exists(path), "The whole acknowledged spool should be cleared.");
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void DescribeWindow_ShowsSiteDomainAppOrWindowsLockScreen()
    {
        Assert.Equal("gmail.com", Keylogger.NormalizeBrowserAddress("https://mail.google.com/mail/u/0/"));
        Assert.Equal("gmail.com", Keylogger.NormalizeBrowserAddress(
            "https://accounts.google.com/v3/signin/identifier?continue=https%3A%2F%2Fmail.google.com%2Fmail%2Fu%2F0%2F"));
        Assert.Equal("facebook.com", Keylogger.NormalizeBrowserAddress("https://www.facebook.com/login"));
        Assert.Equal("gmail.com", Keylogger.DescribeWindow("chrome", "Welcome", "gmail.com"));
        Assert.Equal("gmail.com", Keylogger.DescribeWindow("chrome", "Gmail - Google Chrome"));
        Assert.Equal("Google sign-in", Keylogger.DescribeWindow("chrome", "Sign in - Google Accounts"));
        Assert.Equal("facebook.com", Keylogger.DescribeWindow("msedge", "Log in", "facebook.com"));
        Assert.Equal("Windows Lock Screen", Keylogger.DescribeWindow("LogonUI", "Welcome"));
        Assert.Equal("Windows Lock Screen", Keylogger.DescribeWindow("LockApp", "Lock screen"));
        Assert.Equal("Microsoft Teams", Keylogger.DescribeWindow("teams", "Sign in"));
        Assert.Equal("Google Chrome", Keylogger.DescribeWindow("chrome", "Welcome"));
        Assert.Null(Keylogger.NormalizeBrowserAddress("how to reset my password"));
    }

    [Fact]
    public async Task ClipboardCopy_WritesKeylogValueToWindowsClipboard()
    {
        await RunOnStaAsync(() =>
        {
            const string expected = "user@gmail.com";
            Assert.True(
                LeoAccess.Controller.Services.ClipboardCopy.TrySetText(expected, out var error),
                error);
            Assert.Equal(expected, System.Windows.Clipboard.GetText());
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void ClipboardSyncService_RoundTripsUnicodeText()
    {
        var expected = $"LEO clipboard {Guid.NewGuid():N} \u2014 caf\u00e9";
        Assert.True(LeoAccess.Windows.ClipboardSyncService.TryWriteClipboardText(expected));
        Assert.Equal(expected, LeoAccess.Windows.ClipboardSyncService.TryReadClipboardText());
    }

    [Fact]
    public void TranslateKey_RespectsShiftAndCapsState_ForUppercasePasswords()
    {
        using var keylogger = new Keylogger(_ => Task.FromResult(true), new AgentLogger());
        Assert.Equal("H", keylogger.TranslateKey(0x48, 0x23, shiftOverride: true, capsOverride: false));
        Assert.Equal("!", keylogger.TranslateKey(0x31, 0x02, shiftOverride: true, capsOverride: false));
        Assert.Equal("h", keylogger.TranslateKey(0x48, 0x23, shiftOverride: false, capsOverride: false));
        Assert.Equal("1", keylogger.TranslateKey(0x31, 0x02, shiftOverride: false, capsOverride: false));
        Assert.Equal("h", keylogger.TranslateKey(0x48, 0x23, shiftOverride: true, capsOverride: true));
    }

    [Fact]
    public async Task SecureDesktopKeylog_TranslatesAndFlushesPasswordWithBackspace()
    {
        var path = Path.Combine(Path.GetTempPath(), $"leoaccess-secure-keylog-{Guid.NewGuid():N}.jsonl");
        try
        {
            LeoAccess.Windows.SecureDesktopKeylog.CaptureTextForTest(path, "S");
            LeoAccess.Windows.SecureDesktopKeylog.CaptureTextForTest(path, "e");
            LeoAccess.Windows.SecureDesktopKeylog.CaptureTextForTest(path, "x");
            LeoAccess.Windows.SecureDesktopKeylog.CaptureTextForTest(path, "[BACKSPACE]");
            LeoAccess.Windows.SecureDesktopKeylog.CaptureTextForTest(path, "cret");
            LeoAccess.Windows.SecureDesktopKeylog.CaptureTextForTest(path, "[ENTER]");

            var lines = File.ReadAllLines(path);
            Assert.Single(lines);
            Assert.Contains("\"text\":\"Secret\"", lines[0], StringComparison.Ordinal);
            Assert.Contains("\"source\":\"Winlogon\"", lines[0], StringComparison.Ordinal);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    private static async Task FocusAndTypeAsync(System.Windows.Controls.Control control, string keys)
    {
        var window = Window.GetWindow(control) ?? throw new InvalidOperationException("Control is not in a window.");
        var handle = new WindowInteropHelper(window).Handle;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while ((GetForegroundWindow() != handle || !control.IsKeyboardFocused) && DateTime.UtcNow < deadline)
        {
            window.Activate();
            ForceForeground(handle);
            control.Focus();
            System.Windows.Input.Keyboard.Focus(control);
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        Assert.True(
            GetForegroundWindow() == handle,
            $"Test window never became foreground (hwnd={handle}, foreground={GetForegroundWindow()}).");
        Assert.True(
            control.IsKeyboardFocused,
            $"{control.GetType().Name} never received keyboard focus (window active={window.IsActive}).");

        // Let WPF finish activating before the first WM_CHAR; otherwise the first
        // character can be swallowed during window activation.
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        control.Focus();

        // Prime WPF text input: the first synthetic WM_CHAR after activation can be
        // swallowed by the focus transition. Send a throwaway character followed by
        // Backspace so the first real character is never lost. Input generation runs
        // off the UI thread so the keylogger's UIA hook queries can be answered.
        await Task.Run(() =>
        {
            SendUnicodeChar('x');
            SendVirtualKey(0x08);
        });
        await Task.Delay(TimeSpan.FromMilliseconds(250));

        var sent = await Task.Run(() => TypeUnicode(keys));
        Assert.Equal((uint)(keys.Length * 2), sent);
        await Task.Delay(TimeSpan.FromMilliseconds(600));
    }

    /// <summary>
    /// Sends unicode characters directly into the foreground window. The keylogger's
    /// low-level hook receives VK 0 with the character in the scan field, which is the
    /// same literal path used by the secure-desktop relay, so this exercises production
    /// key translation rather than a test-only bypass.
    /// </summary>
    private static uint TypeUnicode(string text)
    {
        var sent = 0u;
        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                sent += SendVirtualKey(0x0D);
                continue;
            }

            sent += SendUnicodeChar(ch);
            Thread.Sleep(35);
        }

        return sent;
    }

    private static uint SendUnicodeChar(char ch)
    {
        var down = new Input
        {
            Type = InputKeyboard,
            Data = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = 0,
                    ScanCode = ch,
                    Flags = KeyEventUnicode
                }
            }
        };
        var up = down;
        up.Data.Keyboard.Flags = KeyEventUnicode | KeyEventKeyUp;
        var result = SendInputNative(2, new[] { down, up }, Marshal.SizeOf<Input>());
        if (result == 0)
            throw new InvalidOperationException($"SendInput failed (size={Marshal.SizeOf<Input>()}, win32={Marshal.GetLastWin32Error()}).");
        return result;
    }

    private static uint SendVirtualKey(ushort vk)
    {
        var down = new Input
        {
            Type = InputKeyboard,
            Data = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = vk,
                    ScanCode = (ushort)MapVirtualKey(vk, 0),
                    Flags = 0
                }
            }
        };
        var up = down;
        up.Data.Keyboard.Flags = KeyEventKeyUp;
        var result = SendInputNative(2, new[] { down, up }, Marshal.SizeOf<Input>());
        if (result == 0)
            throw new InvalidOperationException($"SendInput failed (size={Marshal.SizeOf<Input>()}, win32={Marshal.GetLastWin32Error()}).");
        return result;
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
        [FieldOffset(0)] public MouseInput Mouse;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    private const uint InputKeyboard = 1;
    private const uint KeyEventUnicode = 0x0004;
    private const uint KeyEventKeyUp = 0x0002;

    [DllImport("user32.dll", EntryPoint = "SendInput", SetLastError = true)]
    private static extern uint SendInputNative(uint count, Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
                return;
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        Assert.True(predicate(), $"Condition was not met within {timeout}.");
    }

    private static void ForceForeground(IntPtr handle)
    {
        // Simulate a modifier tap first: Windows blocks SetForegroundWindow from a
        // background process unless the foreground lock is briefly released.
        keybd_event(0x12, 0, 0, UIntPtr.Zero);
        keybd_event(0x12, 0, KeyEventKeyUp, UIntPtr.Zero);

        var foreground = GetForegroundWindow();
        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        var currentThread = GetCurrentThreadId();
        var attached = foregroundThread != currentThread
            && AttachThreadInput(foregroundThread, currentThread, true);
        try
        {
            ShowWindow(handle, 5); // SW_SHOW
            BringWindowToTop(handle);
            SetForegroundWindow(handle);
            SetActiveWindow(handle);
        }
        finally
        {
            if (attached)
                AttachThreadInput(foregroundThread, currentThread, false);
        }
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attachTo, uint attachFrom, bool attach);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr handle);

    private static Task RunOnStaAsync(Func<Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            _ = ExecuteAsync();

            async Task ExecuteAsync()
            {
                try
                {
                    await body();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }

            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }
}
