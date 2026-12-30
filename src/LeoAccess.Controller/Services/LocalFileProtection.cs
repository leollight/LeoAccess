using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LeoAccess.Controller.Services;

public sealed record FileProtectionStatus(
    Guid HostId,
    string HostName,
    bool Configured,
    bool Unlocked,
    bool AutoUnlockAvailable,
    string Detail);

public sealed record FileProtectionResult(bool Success, string Message, string? Error = null)
{
    public static FileProtectionResult Ok(string message) => new(true, message);
    public static FileProtectionResult Fail(string error) => new(false, error, error);
}

public sealed record ProtectExistingFilesResult(int Protected, int AlreadyProtected, int Failed, string Message);

/// <summary>
/// Local at-rest protection for files under "Leo Access Files".
///
/// Design:
///  - one random AES-256 master key per signed-in account and Host identity;
///  - the master key is wrapped with PBKDF2-SHA256 (PIN) and, on Windows, with DPAPI
///    CurrentUser so the authenticated app can open protected files transparently;
///  - each file is encrypted with AES-256-GCM and a random nonce; the account/Host identity
///    is authenticated as associated data, so a vault copy cannot decrypt another Host's files;
///  - every configure/unlock/lock/protect/read failure is appended to a local JSONL audit log.
///
/// This is transparent at-rest protection, not protection against a local Administrator or
/// privileged malware running as the same Windows user. The PIN is required only when DPAPI
/// auto-unlock is unavailable (another Windows profile or restored file set).
/// </summary>
public sealed class LocalFileProtection : IDisposable
{
    public const string ProtectedExtension = ".leoenc";

    private const int MasterKeySize = 32;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int PinWrapIterations = 210_000;
    private static readonly byte[] Magic = "LEOENC1\0"u8.ToArray();
    private static readonly byte[] DpapiEntropy =
        SHA256.HashData(Encoding.UTF8.GetBytes("LeoAccess.LocalFileProtection.v1"));

    private readonly string _root;
    private readonly string _tempRoot;
    private readonly object _sync = new();
    private readonly Dictionary<string, byte[]> _unlocked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _userLocked = new(StringComparer.OrdinalIgnoreCase);
    private string _accountCode = string.Empty;
    private byte[]? _globalKey;
    private bool _globalUnlocked;

    public LocalFileProtection(string? root = null)
    {
        if (!string.IsNullOrWhiteSpace(root))
        {
            _root = Path.GetFullPath(root.Trim());
        }
        else
        {
            var customRoot = Environment.GetEnvironmentVariable("LEOACCESS_CONTROLLER_ROOT");
            _root = string.IsNullOrWhiteSpace(customRoot)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LeoAccess",
                    "Protection")
                : Path.Combine(Path.GetFullPath(customRoot.Trim()), "Protection");
        }

        _tempRoot = Path.Combine(_root, "OpenTemp");
    }

    public string AccountCode => _accountCode;

    public string AuditLogPath => Path.Combine(
        _root,
        LocalHostStorage.NormalizeAccount(_accountCode),
        "protection-audit.jsonl");

    /// <summary>
    /// Selects the signed-in account. Vaults are partitioned by the permanent AccountCode,
    /// matching Gallery and Keylog storage.
    /// </summary>
    public void SetAccount(string? accountCode)
    {
        var normalized = string.IsNullOrWhiteSpace(accountCode)
            ? string.Empty
            : accountCode.Trim().ToUpperInvariant();
        lock (_sync)
        {
            if (string.Equals(_accountCode, normalized, StringComparison.OrdinalIgnoreCase))
                return;
            _accountCode = normalized;
            ClearUnlockedLocked();
            _userLocked.Clear();
            if (_globalKey is not null)
                CryptographicOperations.ZeroMemory(_globalKey);
            _globalKey = null;
            _globalUnlocked = false;
            ClearOpenTempLocked();
        }
    }

    public bool IsGlobalEnabled
    {
        get { lock (_sync) return LoadGlobalState()?.Enabled == true; }
    }

    public bool IsGlobalConfigured
    {
        get { lock (_sync) return LoadGlobalState() is not null; }
    }

    public bool IsGlobalUnlocked
    {
        get { lock (_sync) return _globalUnlocked && _globalKey is not null; }
    }

    public FileProtectionResult SetGlobalPin(string pin)
    {
        if (!IsFourDigitPin(pin))
            return FileProtectionResult.Fail("Enter exactly four digits for the file-encryption PIN.");

        lock (_sync)
        {
            var accountError = EnsureAccount();
            if (accountError is not null)
                return FileProtectionResult.Fail(accountError);

            var state = LoadGlobalState();
            if (state is not null)
                return FileProtectionResult.Fail(
                    "File encryption already has a PIN. Enter the current PIN to change it.");

            state = new VaultState { HostName = "ACCOUNT" };
            var key = RandomNumberGenerator.GetBytes(MasterKeySize);

            var salt = RandomNumberGenerator.GetBytes(SaltSize);
            state.Salt = Convert.ToBase64String(salt);
            state.Iterations = PinWrapIterations;
            state.PinWrappedKey = Convert.ToBase64String(WrapMasterKey(key, pin, salt, PinWrapIterations));
            state.DpapiWrappedKey = Convert.ToBase64String(
                ProtectedData.Protect(key, DpapiEntropy, DataProtectionScope.CurrentUser));
            state.Enabled = true;
            state.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveGlobalState(state);
            if (_globalKey is not null && !ReferenceEquals(_globalKey, key))
                CryptographicOperations.ZeroMemory(_globalKey);
            _globalKey = key;
            _globalUnlocked = true;
            return FileProtectionResult.Ok("File encryption enabled for all files in this account.");
        }
    }

    public FileProtectionResult ChangeGlobalPin(string currentPin, string newPin)
    {
        if (!IsFourDigitPin(newPin))
            return FileProtectionResult.Fail("Enter exactly four digits for the new PIN.");

        lock (_sync)
        {
            var accountError = EnsureAccount();
            if (accountError is not null)
                return FileProtectionResult.Fail(accountError);
            var state = LoadGlobalState();
            if (state is null)
                return FileProtectionResult.Fail("File encryption is not configured.");
            if (!TryUnwrapMasterKey(state, currentPin, out var key))
                return FileProtectionResult.Fail("The current PIN is incorrect.");

            var salt = RandomNumberGenerator.GetBytes(SaltSize);
            state.Salt = Convert.ToBase64String(salt);
            state.Iterations = PinWrapIterations;
            state.PinWrappedKey = Convert.ToBase64String(WrapMasterKey(key, newPin, salt, PinWrapIterations));
            state.DpapiWrappedKey = Convert.ToBase64String(
                ProtectedData.Protect(key, DpapiEntropy, DataProtectionScope.CurrentUser));
            state.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveGlobalState(state);
            if (_globalKey is not null && !ReferenceEquals(_globalKey, key))
                CryptographicOperations.ZeroMemory(_globalKey);
            _globalKey = key;
            _globalUnlocked = true;
            return FileProtectionResult.Ok("File-encryption PIN changed.");
        }
    }

    public FileProtectionResult EnableGlobalEncryption()
    {
        lock (_sync)
        {
            var state = LoadGlobalState();
            if (state is null)
                return FileProtectionResult.Fail("Set a four-digit PIN before enabling file encryption.");
            state.Enabled = true;
            state.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveGlobalState(state);
            return FileProtectionResult.Ok("File encryption enabled.");
        }
    }

    public FileProtectionResult DisableGlobalEncryption(bool clearConfiguration = false)
    {
        lock (_sync)
        {
            var state = LoadGlobalState();
            if (state is null)
                return FileProtectionResult.Ok("File encryption is disabled.");
            if (clearConfiguration)
            {
                try
                {
                    File.Delete(GlobalVaultPath());
                }
                catch (Exception ex)
                {
                    return FileProtectionResult.Fail(
                        $"Could not remove the file-encryption PIN: {ex.Message}");
                }
                _globalUnlocked = false;
                if (_globalKey is not null)
                    CryptographicOperations.ZeroMemory(_globalKey);
                _globalKey = null;
                ClearOpenTempLocked();
                return FileProtectionResult.Ok(
                    "File encryption disabled. Set a new PIN to enable it again.");
            }

            state.Enabled = false;
            state.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveGlobalState(state);
            return FileProtectionResult.Ok("File encryption disabled.");
        }
    }

    public FileProtectionResult UnlockGlobal(string pin)
    {
        lock (_sync)
        {
            var accountError = EnsureAccount();
            if (accountError is not null)
                return FileProtectionResult.Fail(accountError);
            var state = LoadGlobalState();
            if (state is null)
                return FileProtectionResult.Fail("File encryption is not configured.");
            if (!TryUnwrapMasterKey(state, pin, out var key))
                return FileProtectionResult.Fail("The PIN is incorrect.");
            if (_globalKey is not null)
                CryptographicOperations.ZeroMemory(_globalKey);
            _globalKey = key;
            _globalUnlocked = true;
            state.DpapiWrappedKey = Convert.ToBase64String(
                ProtectedData.Protect(key, DpapiEntropy, DataProtectionScope.CurrentUser));
            state.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveGlobalState(state);
            return FileProtectionResult.Ok("Files unlocked for this session.");
        }
    }

    public void LockGlobal()
    {
        lock (_sync)
        {
            _globalUnlocked = false;
            if (_globalKey is not null)
                CryptographicOperations.ZeroMemory(_globalKey);
            _globalKey = null;
            ClearOpenTempLocked();
        }
    }

    public string ProtectFileGlobal(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("A file path is required.", nameof(path));
        lock (_sync)
        {
            EnsureAccountOrThrow();
            var fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("The file to protect no longer exists.", fullPath);
            if (IsProtectedPath(fullPath))
                return fullPath;
            var key = RequireGlobalKeyForWrite();
            var plaintext = File.ReadAllBytes(fullPath);
            var target = fullPath + ProtectedExtension;
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, EncryptBytes(key, plaintext, BuildGlobalAssociatedData()));
                File.Move(temp, target, overwrite: true);
                try { File.Delete(fullPath); }
                catch
                {
                    try { File.Delete(target); } catch { }
                    throw;
                }
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
            return target;
        }
    }

    public byte[] ReadAllBytesGlobal(string path)
    {
        lock (_sync)
        {
            EnsureAccountOrThrow();
            if (!_globalUnlocked || _globalKey is null)
                throw new InvalidOperationException("Files are locked. Enter the four-digit PIN to unlock them.");
            return DecryptBytes(_globalKey, File.ReadAllBytes(path), BuildGlobalAssociatedData());
        }
    }

    private byte[] RequireGlobalKeyForWrite()
    {
        if (_globalKey is not null)
            return _globalKey;
        var state = LoadGlobalState()
            ?? throw new InvalidOperationException("File encryption is not configured.");
        if (string.IsNullOrWhiteSpace(state.DpapiWrappedKey))
            throw new InvalidOperationException("Enter the file-encryption PIN before saving protected files.");
        try
        {
            _globalKey = ProtectedData.Unprotect(
                Convert.FromBase64String(state.DpapiWrappedKey),
                DpapiEntropy,
                DataProtectionScope.CurrentUser);
            return _globalKey;
        }
        catch
        {
            throw new InvalidOperationException("Enter the file-encryption PIN before saving protected files.");
        }
    }

    private byte[] BuildGlobalAssociatedData() =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"LeoAccess.FileVault|{_accountCode}|GLOBAL"));

    private VaultState? LoadGlobalState()
    {
        try
        {
            var path = GlobalVaultPath();
            return File.Exists(path)
                ? JsonSerializer.Deserialize<VaultState>(File.ReadAllText(path))
                : null;
        }
        catch
        {
            return null;
        }
    }

    private void SaveGlobalState(VaultState state)
    {
        var path = GlobalVaultPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, overwrite: true);
    }

    private string GlobalVaultPath() =>
        Path.Combine(_root, LocalHostStorage.NormalizeAccount(_accountCode), "account-vault.json");

    private static bool IsFourDigitPin(string pin) =>
        pin.Length == 4 && pin.All(char.IsAsciiDigit);

    public FileProtectionStatus GetStatus(Guid hostId, string hostName)
    {
        lock (_sync)
        {
            var state = LoadState(hostId, hostName);
            if (state is null)
            {
                return new FileProtectionStatus(
                    hostId, hostName, false, false, false,
                    "Not configured. Set a PIN to encrypt this Host's saved files.");
            }

            if (!IsUnlocked(hostId, hostName))
                TryAutoUnlockCore(hostId, hostName, state);

            var unlocked = IsUnlocked(hostId, hostName);
            return new FileProtectionStatus(
                hostId,
                hostName,
                true,
                unlocked,
                !string.IsNullOrWhiteSpace(state.DpapiWrappedKey),
                unlocked
                    ? "Protected. This Host's files are encrypted at rest and open transparently for this Windows user."
                    : "Protected and locked. Enter the PIN to open this Host's files.");
        }
    }

    public FileProtectionResult SetPin(Guid hostId, string hostName, string pin, string? existingPin = null)
    {
        if (!IsValidPin(pin))
            return FileProtectionResult.Fail("Use a PIN of 4 to 12 digits.");

        lock (_sync)
        {
            var accountError = EnsureAccount();
            if (accountError is not null)
                return FileProtectionResult.Fail(accountError);

            var state = LoadState(hostId, hostName);
            byte[] masterKey;
            if (state is null)
            {
                masterKey = RandomNumberGenerator.GetBytes(MasterKeySize);
            }
            else if (TryGetUnlockedKey(hostId, hostName, out var unlockedKey))
            {
                masterKey = unlockedKey;
            }
            else if (!string.IsNullOrWhiteSpace(existingPin)
                && TryUnwrapMasterKey(state, existingPin, out var existingKey))
            {
                masterKey = existingKey;
            }
            else
            {
                return FileProtectionResult.Fail("Enter the current PIN before changing it.");
            }

            var salt = RandomNumberGenerator.GetBytes(SaltSize);
            var wrapped = WrapMasterKey(masterKey, pin, salt, PinWrapIterations);
            state ??= new VaultState { HostId = hostId, HostName = hostName };
            state.HostId = hostId;
            state.HostName = hostName;
            state.Salt = Convert.ToBase64String(salt);
            state.Iterations = PinWrapIterations;
            state.PinWrappedKey = Convert.ToBase64String(wrapped);
            state.DpapiWrappedKey = Convert.ToBase64String(
                ProtectedData.Protect(masterKey, DpapiEntropy, DataProtectionScope.CurrentUser));
            state.UpdatedUtc = DateTimeOffset.UtcNow;

            SaveState(hostId, hostName, state);
            var hostKey = HostKey(hostId, hostName);
            if (_unlocked.Remove(hostKey, out var previousKey))
                CryptographicOperations.ZeroMemory(previousKey);
            _unlocked[hostKey] = masterKey;
            _userLocked.Remove(hostKey);
            WriteAudit(hostId, hostName, "SetPin", "Success", null,
                $"PBKDF2-SHA256 {PinWrapIterations} iterations; DPAPI CurrentUser auto-unlock enabled.");
            return FileProtectionResult.Ok(
                "PIN configured. This Host's newly saved files are encrypted at rest and open transparently for this Windows user.");
        }
    }

    public FileProtectionResult Unlock(Guid hostId, string hostName, string pin)
    {
        lock (_sync)
        {
            var accountError = EnsureAccount();
            if (accountError is not null)
                return FileProtectionResult.Fail(accountError);

            var state = LoadState(hostId, hostName);
            if (state is null)
                return FileProtectionResult.Fail("Set a PIN before unlocking file protection.");

            if (!TryUnwrapMasterKey(state, pin, out var masterKey))
            {
                WriteAudit(hostId, hostName, "Unlock", "Failed", null, "Incorrect PIN or damaged vault.");
                return FileProtectionResult.Fail("The PIN is incorrect.");
            }

            // Refresh the CurrentUser DPAPI copy so a restored vault unlocks transparently
            // for this Windows user on subsequent launches.
            state.DpapiWrappedKey = Convert.ToBase64String(
                ProtectedData.Protect(masterKey, DpapiEntropy, DataProtectionScope.CurrentUser));
            state.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveState(hostId, hostName, state);
            _unlocked[HostKey(hostId, hostName)] = masterKey;
            _userLocked.Remove(HostKey(hostId, hostName));
            WriteAudit(hostId, hostName, "Unlock", "Success", null, "PIN accepted.");
            return FileProtectionResult.Ok("File protection unlocked for this Host.");
        }
    }

    public FileProtectionResult Lock(Guid hostId, string hostName)
    {
        lock (_sync)
        {
            if (_unlocked.Remove(HostKey(hostId, hostName), out var lockedKey))
                CryptographicOperations.ZeroMemory(lockedKey);
            _userLocked.Add(HostKey(hostId, hostName));
            ClearOpenTempLocked();
            WriteAudit(hostId, hostName, "Lock", "Success", null, null);
            return FileProtectionResult.Ok("File protection locked. The PIN is required to open protected files.");
        }
    }

    public void LockAll()
    {
        lock (_sync)
        {
            foreach (var key in _unlocked.Keys)
                _userLocked.Add(key);
            ClearUnlockedLocked();
            ClearOpenTempLocked();
        }
    }

    public bool IsProtectedPath(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && path.EndsWith(ProtectedExtension, StringComparison.OrdinalIgnoreCase);

    public string DisplayNameForPath(string path) =>
        IsProtectedPath(path)
            ? Path.GetFileName(path)[..^ProtectedExtension.Length]
            : Path.GetFileName(path);

    public string ProtectFile(Guid hostId, string hostName, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("A file path is required.", nameof(path));

        if (IsGlobalEnabled)
            return ProtectFileGlobal(path);

        lock (_sync)
        {
            EnsureAccountOrThrow();
            var fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("The file to protect no longer exists.", fullPath);
            if (IsProtectedPath(fullPath))
                return fullPath;

            var key = RequireKey(hostId, hostName);
            var plaintext = File.ReadAllBytes(fullPath);
            var target = fullPath + ProtectedExtension;
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var encrypted = EncryptBytes(key, plaintext, BuildAssociatedData(hostId, hostName));
                File.WriteAllBytes(temp, encrypted);
                File.Move(temp, target, overwrite: true);
                try
                {
                    File.Delete(fullPath);
                }
                catch
                {
                    // A locked original must not leave a half-protected pair. Restore the
                    // original name and remove the encrypted copy so the index stays truthful.
                    try { File.Delete(target); } catch { }
                    throw;
                }
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }

            WriteAudit(hostId, hostName, "Protect", "Success", Path.GetFileName(fullPath), null);
            return target;
        }
    }

    /// <summary>
    /// Encrypts an in-memory payload (for example a video thumbnail sidecar)
    /// with the same account/Host associated data as a normal protected file.
    /// </summary>
    public void ProtectBytesToFile(Guid hostId, string hostName, byte[] plaintext, string targetPath)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("A target path is required.", nameof(targetPath));

        byte[] key;
        byte[] associatedData;
        if (IsGlobalEnabled)
        {
            key = RequireGlobalKeyForWrite();
            associatedData = BuildGlobalAssociatedData();
        }
        else
        {
            key = RequireKey(hostId, hostName);
            associatedData = BuildAssociatedData(hostId, hostName);
        }

        var fullTarget = Path.GetFullPath(targetPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullTarget)!);
        var temp = fullTarget + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, EncryptBytes(key, plaintext, associatedData));
            File.Move(temp, fullTarget, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    public byte[] ReadAllBytes(Guid hostId, string hostName, string path, bool auditAccess = true)
    {
        if (!IsProtectedPath(path))
            return File.ReadAllBytes(path);

        lock (_sync)
        {
            EnsureAccountOrThrow();
            var payload = File.ReadAllBytes(path);
            if (_globalKey is not null && _globalUnlocked)
            {
                try
                {
                    var globalPlaintext = DecryptBytes(_globalKey, payload, BuildGlobalAssociatedData());
                    if (auditAccess)
                        WriteAudit(hostId, hostName, "Read", "Success", DisplayNameForPath(path), "Account-wide vault.");
                    return globalPlaintext;
                }
                catch (CryptographicException)
                {
                    // Older per-Host vault: fall through to the Host key.
                }
            }
            var key = RequireKey(hostId, hostName);
            var plaintext = DecryptBytes(key, payload, BuildAssociatedData(hostId, hostName));
            if (auditAccess)
                WriteAudit(hostId, hostName, "Read", "Success", DisplayNameForPath(path), null);
            return plaintext;
        }
    }

    /// <summary>
    /// Decrypts a protected file into a short-lived local file for the user's default viewer.
    /// The Host gallery keeps only the encrypted original.
    /// </summary>
    public string DecryptToOpenTemp(Guid hostId, string hostName, string path)
    {
        var plaintext = ReadAllBytes(hostId, hostName, path);
        Directory.CreateDirectory(_tempRoot);
        try
        {
            foreach (var old in Directory.EnumerateFiles(_tempRoot))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddHours(-2))
                        File.Delete(old);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }

        var originalName = DisplayNameForPath(path);
        var extension = Path.GetExtension(originalName);
        var name = Path.GetFileNameWithoutExtension(originalName);
        var target = Path.Combine(_tempRoot, $"{name}_{Guid.NewGuid():N}{extension}");
        try
        {
            File.WriteAllBytes(target, plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
        WriteAudit(hostId, hostName, "Open", "Success", originalName, "Decrypted to the local viewer temp folder.");
        return target;
    }

    private byte[] RequireKey(Guid hostId, string hostName)
    {
        if (TryGetUnlockedKey(hostId, hostName, out var key))
            return key;

        var state = LoadState(hostId, hostName);
        if (state is null)
            throw new InvalidOperationException(
                "File protection is not configured for this Host. Open Files > File Protection and set a PIN.");
        if (TryAutoUnlockCore(hostId, hostName, state) && TryGetUnlockedKey(hostId, hostName, out key))
            return key;

        throw new InvalidOperationException(
            "File protection is locked. Open Files > File Protection and enter the PIN.");
    }

    private bool TryAutoUnlockCore(Guid hostId, string hostName, VaultState state)
    {
        if (IsUnlocked(hostId, hostName))
            return true;
        // A deliberate in-app Lock overrides DPAPI auto-unlock until the PIN is entered.
        if (_userLocked.Contains(HostKey(hostId, hostName)))
            return false;
        if (string.IsNullOrWhiteSpace(state.DpapiWrappedKey))
            return false;

        try
        {
            var wrapped = Convert.FromBase64String(state.DpapiWrappedKey);
            var key = ProtectedData.Unprotect(wrapped, DpapiEntropy, DataProtectionScope.CurrentUser);
            if (key.Length != MasterKeySize)
                return false;
            _unlocked[HostKey(hostId, hostName)] = key;
            WriteAudit(hostId, hostName, "AutoUnlock", "Success", null, "DPAPI CurrentUser.");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryGetUnlockedKey(Guid hostId, string hostName, out byte[] key)
    {
        if (_unlocked.TryGetValue(HostKey(hostId, hostName), out var found))
        {
            key = found;
            return true;
        }

        key = Array.Empty<byte>();
        return false;
    }

    private bool IsUnlocked(Guid hostId, string hostName) =>
        _unlocked.ContainsKey(HostKey(hostId, hostName));

    private static bool TryUnwrapMasterKey(VaultState state, string pin, out byte[] masterKey)
    {
        masterKey = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(state.PinWrappedKey) || string.IsNullOrWhiteSpace(state.Salt))
            return false;

        try
        {
            var salt = Convert.FromBase64String(state.Salt);
            var wrapped = Convert.FromBase64String(state.PinWrappedKey);
            if (wrapped.Length < NonceSize + TagSize + MasterKeySize)
                return false;

            var kek = Rfc2898DeriveBytes.Pbkdf2(
                pin,
                salt,
                state.Iterations <= 0 ? PinWrapIterations : state.Iterations,
                HashAlgorithmName.SHA256,
                MasterKeySize);
            var nonce = wrapped.AsSpan(0, NonceSize);
            var tag = wrapped.AsSpan(NonceSize, TagSize);
            var cipher = wrapped.AsSpan(NonceSize + TagSize);
            masterKey = new byte[cipher.Length];
            using var aes = new AesGcm(kek, TagSize);
            aes.Decrypt(nonce, cipher, tag, masterKey);
            return true;
        }
        catch
        {
            masterKey = Array.Empty<byte>();
            return false;
        }
    }

    private static byte[] WrapMasterKey(byte[] masterKey, string pin, byte[] salt, int iterations)
    {
        var kek = Rfc2898DeriveBytes.Pbkdf2(
            pin, salt, iterations, HashAlgorithmName.SHA256, MasterKeySize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[masterKey.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(kek, TagSize))
        {
            aes.Encrypt(nonce, masterKey, cipher, tag);
        }

        var result = new byte[NonceSize + TagSize + cipher.Length];
        nonce.CopyTo(result, 0);
        tag.CopyTo(result, NonceSize);
        cipher.CopyTo(result, NonceSize + TagSize);
        return result;
    }

    private static byte[] EncryptBytes(byte[] key, byte[] plaintext, byte[] associatedData)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plaintext, cipher, tag, associatedData);
        }

        var result = new byte[Magic.Length + NonceSize + TagSize + cipher.Length];
        Magic.CopyTo(result, 0);
        nonce.CopyTo(result, Magic.Length);
        tag.CopyTo(result, Magic.Length + NonceSize);
        cipher.CopyTo(result, Magic.Length + NonceSize + TagSize);
        return result;
    }

    private static byte[] DecryptBytes(byte[] key, byte[] payload, byte[] associatedData)
    {
        if (payload.Length < Magic.Length + NonceSize + TagSize
            || !payload.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new CryptographicException("The protected file header is invalid.");
        }

        var nonce = payload.AsSpan(Magic.Length, NonceSize);
        var tag = payload.AsSpan(Magic.Length + NonceSize, TagSize);
        var cipher = payload.AsSpan(Magic.Length + NonceSize + TagSize);
        var plaintext = new byte[cipher.Length];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, cipher, tag, plaintext, associatedData);
        return plaintext;
    }

    private byte[] BuildAssociatedData(Guid hostId, string hostName) =>
        Encoding.UTF8.GetBytes(
            $"LEOACCESS|{_accountCode}|{HostKey(hostId, hostName)}");

    private static string HostKey(Guid hostId, string hostName) =>
        hostId == Guid.Empty
            ? "name:" + (hostName ?? string.Empty).Trim().ToUpperInvariant()
            : "id:" + hostId.ToString("N");

    private string? EnsureAccount() =>
        string.IsNullOrWhiteSpace(_accountCode)
            ? "Sign in before configuring protected file storage."
            : null;

    private void EnsureAccountOrThrow()
    {
        var error = EnsureAccount();
        if (error is not null)
            throw new InvalidOperationException(error);
    }

    private VaultState? LoadState(Guid hostId, string hostName)
    {
        try
        {
            var path = VaultPath(hostId, hostName);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<VaultState>(File.ReadAllText(path))
                : null;
        }
        catch
        {
            return null;
        }
    }

    private void SaveState(Guid hostId, string hostName, VaultState state)
    {
        var path = VaultPath(hostId, hostName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, overwrite: true);
    }

    private string VaultPath(Guid hostId, string hostName)
    {
        var host = LocalHostStorage.HostFolder(_accountCode, hostId, hostName);
        return Path.Combine(
            _root,
            LocalHostStorage.NormalizeAccount(_accountCode),
            "Hosts",
            Path.GetFileName(host),
            "vault.json");
    }

    private void WriteAudit(Guid hostId, string hostName, string action, string outcome, string? fileName, string? detail)
    {
        try
        {
            var directory = Path.Combine(
                _root, LocalHostStorage.NormalizeAccount(_accountCode));
            Directory.CreateDirectory(directory);
            var entry = JsonSerializer.Serialize(new
            {
                timestampUtc = DateTimeOffset.UtcNow,
                account = _accountCode,
                hostId,
                hostName,
                action,
                outcome,
                fileName,
                detail
            });
            File.AppendAllText(Path.Combine(directory, "protection-audit.jsonl"), entry + Environment.NewLine);
        }
        catch
        {
            // The audit log is best-effort; encryption must not fail because the log is locked.
        }
    }

    private void ClearUnlockedLocked()
    {
        foreach (var key in _unlocked.Values)
            CryptographicOperations.ZeroMemory(key);
        _unlocked.Clear();
    }

    private void ClearOpenTempLocked()
    {
        try
        {
            if (!Directory.Exists(_tempRoot))
                return;
            foreach (var file in Directory.EnumerateFiles(_tempRoot))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    public void Dispose()
    {
        LockAll();
        LockGlobal();
    }

    private static bool IsValidPin(string pin) =>
        !string.IsNullOrWhiteSpace(pin)
        && pin.Length is >= 4 and <= 12
        && pin.All(char.IsAsciiDigit);

    private sealed class VaultState
    {
        public int Version { get; set; } = 1;
        public Guid HostId { get; set; }
        public string HostName { get; set; } = string.Empty;
        public string Salt { get; set; } = string.Empty;
        public int Iterations { get; set; } = PinWrapIterations;
        public string PinWrappedKey { get; set; } = string.Empty;
        public string DpapiWrappedKey { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    }
}
