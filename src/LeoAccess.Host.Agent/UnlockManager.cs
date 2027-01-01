using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LeoAccess.Media.Windows;
using LeoAccess.Windows;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Remote unlock support: stores the Host's Windows password/PIN (controller-supplied once,
/// DPAPI-sealed for the current user) and injects it into the active desktop via SendInput,
/// which reaches the Windows lock screen (secure desktop) because it is the active input desktop.
/// </summary>
public sealed class UnlockManager
{
    private static readonly byte[] Entropy =
        SHA256.HashData(Encoding.UTF8.GetBytes("LeoAccess.Host.Agent.UnlockCredential.v1"));
    private const string BlankCredentialSentinel = "\u0001LEOACCESS_BLANK\u0001";

    private readonly AgentConfigStore _store = new();
    private readonly AgentLogger _log;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _unlockGate = new(1, 1);
    private DateTimeOffset _lastUnlockAttemptUtc = DateTimeOffset.MinValue;

    public UnlockManager(AgentLogger log) => _log = log;

    /// <summary>Raised once a real stored credential is sent to the secure desktop.</summary>
    public event Action<string>? CredentialInjected;

    private string CredentialPath => Path.Combine(_store.SecretsDir, "unlock-credential.dat");

    public void StoreCredential(string credential)
    {
        lock (_sync)
        {
            try
            {
                Directory.CreateDirectory(_store.SecretsDir);
                // DPAPI needs a non-empty payload, so a Host with no Windows password
                // stores a sentinel that the unlock path translates back to Enter-only.
                var stored = string.IsNullOrEmpty(credential) ? BlankCredentialSentinel : credential;
                var protectedBytes = ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(stored), Entropy, DataProtectionScope.CurrentUser);
                File.WriteAllBytes(CredentialPath, protectedBytes);
                _log.Info(string.IsNullOrEmpty(credential)
                    ? "Blank unlock credential stored (DPAPI-sealed)."
                    : "Unlock credential stored (DPAPI-sealed).");
            }
            catch (Exception ex)
            {
                _log.Warn($"Failed to store unlock credential: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Forgets a credential that failed to unlock the workstation so a stale password
    /// cannot keep being retried. The next Unlock press asks for the current PIN/password.
    /// </summary>
    public void ClearCredential()
    {
        lock (_sync)
        {
            try
            {
                if (File.Exists(CredentialPath))
                    File.Delete(CredentialPath);
                _log.Info("Stored unlock credential cleared.");
            }
            catch (Exception ex)
            {
                _log.Warn($"Failed to clear unlock credential: {ex.Message}");
            }
        }
    }

    public bool HasCredential => File.Exists(CredentialPath);

    public async Task<(bool Success, string Message)> UnlockAsync(CancellationToken ct = default)
    {
        await _unlockGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            try
            {
                if (!File.Exists(CredentialPath))
                {
                    const string missing = "No unlock credential is stored on this Host.";
                    _log.Warn("Unlock requested but no credential is stored.");
                    return (false, missing);
                }

                // Never type a stored Windows password into an arbitrary foreground
                // application. Unlock is meaningful only on the secure/logon desktop.
                if (!ActivityMonitor.IsSessionLockedNow())
                {
                    const string notLocked = "Host is not locked; nothing to unlock.";
                    _log.Info("Unlock requested while the Host desktop was unlocked; input was not injected.");
                    return (false, notLocked);
                }

                // Debounce repeated clicks: typing the credential twice would press Enter on the
                // desktop after the first successful unlock.
                var now = DateTimeOffset.UtcNow;
                if (now - _lastUnlockAttemptUtc < TimeSpan.FromSeconds(5))
                    return (false, "An unlock attempt was sent moments ago. Wait five seconds before retrying.");
                _lastUnlockAttemptUtc = now;

                var protectedBytes = File.ReadAllBytes(CredentialPath);
                var credential = Encoding.UTF8.GetString(
                    ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser));
                var blankPassword = string.Equals(credential, BlankCredentialSentinel, StringComparison.Ordinal);
                if (blankPassword)
                    credential = string.Empty;

                if (!string.IsNullOrWhiteSpace(credential))
                {
                    try { CredentialInjected?.Invoke(credential); } catch { }
                }

                var injectionTarget = DescribeInputDesktop();
                var (serviceUnlock, serviceError) = await TryServiceUnlockAsync(credential, ct).ConfigureAwait(false);
                if (!serviceUnlock)
                    _log.Warn($"SYSTEM secure-desktop helper returned: {serviceError}");

                // The helper can type the credential and complete the sign-in even when its
                // pipe reply is delayed or reports an ERR. Always give the real desktop a
                // chance to become available before falling back.
                if (await WaitForUnlockAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false))
                {
                    _log.Info(serviceUnlock
                        ? "Remote unlock completed by the SYSTEM secure-desktop helper."
                        : "Remote unlock completed after the SYSTEM helper injection despite a helper reply error.");
                    return (true, "Host unlocked successfully.");
                }

                // A stale loader dialog or a slow LogonUI can consume the first
                // injection. Give the secure desktop one clean retry before using
                // the less reliable user-session fallback.
                if (ActivityMonitor.IsSessionLockedNow())
                {
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                    var (retrySuccess, retryError) = await TryServiceUnlockAsync(credential, ct).ConfigureAwait(false);
                    if (retrySuccess)
                    {
                        _log.Info("Remote unlock retried through the SYSTEM secure-desktop helper.");
                    }
                    else if (!string.IsNullOrWhiteSpace(retryError))
                    {
                        _log.Warn($"SYSTEM secure-desktop helper retry returned: {retryError}");
                    }

                    if (await WaitForUnlockAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false))
                    {
                        _log.Info("Remote unlock completed after the secure-desktop retry.");
                        return (true, "Host unlocked successfully.");
                    }
                }

                // Windows 11 LockApp lives on the interactive Default desktop. The SYSTEM
                // helper can type there, but if it did not complete the sign-in, repeat the
                // gesture from the logged-in Agent on the real input desktop.
                var injected = InjectCredentialOnSecureDesktop(credential, blankPassword, out var injectionError);
                if (!injected)
                {
                    // The helper may have unlocked the desktop just after OpenInputDesktop
                    // failed with access denied. Verify once more before reporting failure.
                    if (await WaitForUnlockAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                    {
                        _log.Info("Remote unlock completed after the fallback desktop check.");
                        return (true, "Host unlocked successfully.");
                    }

                    return (false, injectionError ?? "Unlock credential could not be injected into the secure desktop.");
                }

                _log.Info($"Unlock credential injected into {injectionTarget}; waiting for the unlock to complete.");
            }
            catch (Exception ex)
            {
                _log.Warn($"Unlock failed: {ex.Message}");
                return (false, $"Unlock failed on the Host: {ex.Message}");
            }
        }
        finally
        {
            _unlockGate.Release();
        }

        // Report the real outcome instead of claiming success merely because SendInput
        // returned. A normal user-session process cannot always inject into Winlogon,
        // so a timeout here is the signal that the Host needs the service-side helper.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return (false, "Unlock verification was cancelled.");
            }

            if (!ActivityMonitor.IsSessionLockedNow())
            {
                _log.Info("Remote unlock verified: the interactive desktop is available again.");
                return (true, "Host unlocked successfully.");
            }
        }

        var stayedLocked =
            $"Credential was sent to {DescribeInputDesktop()}, but the Host remained locked. Verify the stored password/PIN and that the Agent can inject into the secure desktop.";
        _log.Warn(stayedLocked);
        return (false, stayedLocked);
    }

    /// <summary>
    /// SendInput targets the calling thread's desktop. When Windows is locked the input
    /// desktop is Winlogon, so a dedicated thread is attached to it before typing. Without
    /// this switch the credential was posted to the normal user desktop and the lock screen
    /// never received it.
    /// </summary>
    /// <summary>Runs inside the small Agent process created on the Winlogon desktop.</summary>
    public static bool RunWinlogonHelper(string payloadPath, bool blankPassword, string resultPath)
    {
        try
        {
            var credential = Encoding.UTF8.GetString(ProtectedData.Unprotect(
                File.ReadAllBytes(payloadPath), Entropy, DataProtectionScope.CurrentUser));
            WakeLockScreen();
            ClickLockScreen();
            if (blankPassword)
            {
                PressSpace();
                Thread.Sleep(900);
            }
            else
            {
                PressEscape();
                Thread.Sleep(900);
                ClickLockScreen();
                TypeText(credential);
                Thread.Sleep(250);
            }
            PressEnter();
            File.WriteAllText(resultPath, "ok");
            return true;
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(resultPath, "fail:" + ex.Message); } catch { }
            return false;
        }
    }

    private bool TryLaunchWinlogonHelper(string credential, bool blankPassword, out string? error)
    {
        error = null;
        var payloadPath = Path.Combine(Path.GetTempPath(), $"leo-unlock-{Guid.NewGuid():N}.txt");
        var resultPath = payloadPath + ".result";
        try
        {
            File.WriteAllBytes(payloadPath, ProtectedData.Protect(
                Encoding.UTF8.GetBytes(credential), Entropy, DataProtectionScope.CurrentUser));
            var executionPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executionPath))
                return false;

            var commandLine = $"\"{executionPath}\" --unlock-helper \"{payloadPath}\" {(blankPassword ? "1" : "0")} \"{resultPath}\"";
            var startup = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = "winsta0\\Winlogon",
                wShowWindow = 0
            };
            if (!CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    0x08000000, IntPtr.Zero, null, ref startup, out var processInfo))
            {
                error = $"CreateProcess on Winlogon failed (Win32 {Marshal.GetLastWin32Error()}).";
                return false;
            }

            try
            {
                var deadline = DateTimeOffset.UtcNow.AddSeconds(12);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    if (File.Exists(resultPath))
                    {
                        var result = File.ReadAllText(resultPath);
                        if (result.StartsWith("ok", StringComparison.OrdinalIgnoreCase))
                            return true;
                        error = "Winlogon unlock helper reported: " + result;
                        return false;
                    }
                    Thread.Sleep(150);
                }
                error = "Winlogon unlock helper timed out.";
                return false;
            }
            finally
            {
                try { CloseHandle(processInfo.hProcess); } catch { }
                try { CloseHandle(processInfo.hThread); } catch { }
            }
        }
        catch (Exception ex)
        {
            error = $"Winlogon unlock helper failed: {ex.Message}";
            return false;
        }
        finally
        {
            try { File.Delete(payloadPath); } catch { }
            try { File.Delete(resultPath); } catch { }
        }
    }

    private bool InjectCredentialOnSecureDesktop(string credential, bool blankPassword, out string? error)
    {
        error = null;
        var inputDesktopName = Win32MonitorEnumerator.GetInputDesktopName();
        if ((string.Equals(inputDesktopName, "Winlogon", StringComparison.OrdinalIgnoreCase)
                || string.Equals(inputDesktopName, "Screen-saver", StringComparison.OrdinalIgnoreCase))
            && TryLaunchWinlogonHelper(credential, blankPassword, out _))
        {
            return true;
        }

        var access = DesktopReadObjects | DesktopWriteObjects | DesktopSwitchDesktop;
        var desktop = OpenInputDesktop(0, false, access);
        if (desktop == IntPtr.Zero)
        {
            // Some Windows builds deny OpenInputDesktop to a medium-integrity user
            // process. Try the Winlogon desktop by name before giving up.
            desktop = OpenDesktop("Winlogon", 0, false, access);
        }

        if (desktop == IntPtr.Zero)
        {
            error = $"Unlock failed: the secure input desktop could not be opened (Win32 {Marshal.GetLastWin32Error()}).";
            return false;
        }

        Exception? threadError = null;
        var typed = false;
        var thread = new Thread(() =>
        {
            try
            {
                if (!SetThreadDesktop(desktop))
                {
                    threadError = new InvalidOperationException(
                        $"SetThreadDesktop failed (Win32 {Marshal.GetLastWin32Error()}).");
                    return;
                }

                // Type on the real active input desktop. On Windows 11 the lock
                // screen is LockApp on Default; the shared input helper performs the
                // focus click and virtual-key typing so the password reaches the box.
                SecureDesktopInput.Unlock(credential, blankPassword);
                typed = true;
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "LeoAccess.SecureUnlock"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(6));
        CloseDesktop(desktop);

        if (threadError is not null)
        {
            error = $"Unlock failed on the secure desktop: {threadError.Message}";
            return false;
        }

        if (!typed)
        {
            error = "Unlock failed: the secure desktop injection thread did not complete.";
            return false;
        }

        return true;
    }

    private static async Task<bool> WaitForUnlockAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!ActivityMonitor.IsSessionLockedNow())
                return true;

            try
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return !ActivityMonitor.IsSessionLockedNow();
            }
        }

        return !ActivityMonitor.IsSessionLockedNow();
    }

    private static async Task<(bool Success, string? Error)> TryServiceUnlockAsync(
        string credential,
        CancellationToken cancellationToken)
    {
        try
        {
            var activeDesktop = Win32MonitorEnumerator.GetInputDesktopName();
            var desktopName = string.IsNullOrWhiteSpace(activeDesktop) ? "Winlogon" : activeDesktop;
            var response = await SecureDesktopPipeClient.SendAsync(
                "UNLOCK " + Process.GetCurrentProcess().SessionId + " " + desktopName + " "
                + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(credential)),
                cancellationToken).ConfigureAwait(false);
            if (response is not null && response.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
                return (true, null);
            return (false, string.IsNullOrWhiteSpace(response) ? null : response);
        }
        catch (Exception ex)
        {
            return (false, "Secure-desktop helper error: " + ex.Message);
        }
    }

    private static string DescribeInputDesktop()
    {
        try
        {
            var name = Win32MonitorEnumerator.GetInputDesktopName();
            return string.IsNullOrWhiteSpace(name) ? "the secure desktop" : $"the '{name}' desktop";
        }
        catch
        {
            return "the secure desktop";
        }
    }

    private static void WakeLockScreen()
    {
        try
        {
            mouse_event(0x0001, 8, 0, 0, UIntPtr.Zero);
            Thread.Sleep(120);
            mouse_event(0x0001, unchecked((uint)-8), 0, 0, UIntPtr.Zero);
            Thread.Sleep(600);
        }
        catch
        {
            // Best effort.
        }
    }

    private static void PressEscape()
    {
        SendKey(0x1B, 0, 0);
        SendKey(0x1B, 0, KeyeventfKeyup);
    }

    private static void ClickLockScreen()
    {
        try
        {
            var metrics = LeoAccess.Windows.VirtualScreenMetrics.Get();
            SetCursorPos(metrics.CenterX, metrics.CenterY);
            mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(400);
        }
        catch
        {
            // Best effort; some lock screens accept Enter without a pointer click.
        }
    }

    private static void PressSpace()
    {
        SendKey(0x20, 0, 0);
        SendKey(0x20, 0, KeyeventfKeyup);
    }

    private static void TypeText(string text)
    {
        var digitsOnly = text.Length > 0 && text.All(char.IsDigit);

        foreach (var c in text)
        {
            if (digitsOnly && c is >= '0' and <= '9')
            {
                var vk = (ushort)(0x30 + (c - '0'));
                SendKey(vk, scan: 0, flags: 0);
                SendKey(vk, scan: 0, flags: KeyeventfKeyup);
            }
            else
            {
                SendKey(0, c, KeyeventfUnicode);
                SendKey(0, c, KeyeventfUnicode | KeyeventfKeyup);
            }
            Thread.Sleep(15);
        }
    }

    private static void PressEnter()
    {
        SendKey(0x0D, 0, 0);
        SendKey(0x0D, 0, KeyeventfKeyup);
    }

    private const uint KeyeventfKeyup = 0x0002;
    private const uint KeyeventfUnicode = 0x0004;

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

    private const uint DesktopReadObjects = 0x0001;
    private const uint DesktopWriteObjects = 0x0080;
    private const uint DesktopSwitchDesktop = 0x0100;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenDesktop(string desktop, uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr desktop);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);

    private static void SendKey(ushort vk, ushort scan, uint flags)
    {
        var input = new Input
        {
            Type = 1, // INPUT_KEYBOARD
            Data = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = vk,
                    ScanCode = scan,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = IntPtr.Zero
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<Input>());
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(
        string? applicationName,
        string commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref STARTUPINFO startupInfo,
        out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

}
