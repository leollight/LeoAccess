using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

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
    private DateTimeOffset _lastUnlockAttemptUtc = DateTimeOffset.MinValue;

    public UnlockManager(AgentLogger log) => _log = log;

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

    public bool HasCredential => File.Exists(CredentialPath);

    public async Task<(bool Success, string Message)> UnlockAsync(CancellationToken ct = default)
    {
        lock (_sync)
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

                var injected = InjectCredentialOnSecureDesktop(credential, blankPassword, out var injectionError);
                if (!injected)
                    return (false, injectionError ?? "Unlock credential could not be injected into the secure desktop.");

                _log.Info("Unlock credential injected into the secure desktop; waiting for the unlock to complete.");
            }
            catch (Exception ex)
            {
                _log.Warn($"Unlock failed: {ex.Message}");
                return (false, $"Unlock failed on the Host: {ex.Message}");
            }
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

        const string stayedLocked =
            "Credential was sent, but the Host remained locked. Verify the stored password/PIN and that the Agent can inject into the secure desktop.";
        _log.Warn(stayedLocked);
        return (false, stayedLocked);
    }

    /// <summary>
    /// SendInput targets the calling thread's desktop. When Windows is locked the input
    /// desktop is Winlogon, so a dedicated thread is attached to it before typing. Without
    /// this switch the credential was posted to the normal user desktop and the lock screen
    /// never received it.
    /// </summary>
    private bool InjectCredentialOnSecureDesktop(string credential, bool blankPassword, out string? error)
    {
        error = null;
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

                // Focus the sign-in surface. On Windows 10/11 the lock screen is
                // LockApp on the Default desktop, not a Winlogon window.
                ClickLockScreen();
                if (blankPassword)
                {
                    PressSpace();
                    Thread.Sleep(700);
                }
                else
                {
                    TypeText(credential);
                }

                PressEnter();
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

    private static void ClickLockScreen()
    {
        try
        {
            var width = Math.Max(1, GetSystemMetrics(0));
            var height = Math.Max(1, GetSystemMetrics(1));
            SetCursorPos(width / 2, height / 2);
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
}
