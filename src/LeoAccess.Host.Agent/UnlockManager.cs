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
                var protectedBytes = ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(credential), Entropy, DataProtectionScope.CurrentUser);
                File.WriteAllBytes(CredentialPath, protectedBytes);
                _log.Info("Unlock credential stored (DPAPI-sealed).");
            }
            catch (Exception ex)
            {
                _log.Warn($"Failed to store unlock credential: {ex.Message}");
            }
        }
    }

    public bool HasCredential => File.Exists(CredentialPath);

    public (bool Success, string Message) Unlock()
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

                // Debounce repeated clicks: typing the credential twice would press Enter on the
                // desktop after the first successful unlock.
                var now = DateTimeOffset.UtcNow;
                if (now - _lastUnlockAttemptUtc < TimeSpan.FromSeconds(5))
                    return (false, "An unlock attempt was sent moments ago. Wait five seconds before retrying.");
                _lastUnlockAttemptUtc = now;

                var protectedBytes = File.ReadAllBytes(CredentialPath);
                var credential = Encoding.UTF8.GetString(
                    ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser));

                TypeText(credential);
                PressEnter();
                _log.Info("Unlock credential injected into the active desktop.");
                return (true, "Unlock credential was sent to the Host lock screen.");
            }
            catch (Exception ex)
            {
                _log.Warn($"Unlock failed: {ex.Message}");
                return (false, $"Unlock failed on the Host: {ex.Message}");
            }
        }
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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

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
