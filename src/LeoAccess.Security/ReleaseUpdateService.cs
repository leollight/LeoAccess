using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LeoAccess.Contracts.Updates;

namespace LeoAccess.Security;

public interface IAuthenticodeVerifier
{
    AuthenticodeVerificationResult VerifyFile(string filePath);
}

public sealed record AuthenticodeVerificationResult(
    bool IsSignedAndValid,
    string? SignerSubject,
    string DiagnosticMessage,
    string? SignerThumbprint = null,
    bool HasValidTimestamp = false,
    bool IsChainTrusted = false,
    bool IsCertificateExpired = false,
    string StatusCode = "Unknown");

public sealed record AuthenticodePolicy(
    bool RequireSignature = true,
    bool RequireTimestamp = false,
    string? ExpectedSignerSubject = null,
    string? ExpectedSignerThumbprint = null);

public static class AuthenticodePolicyEvaluator
{
    public static (bool IsAllowed, string FailureReason) Evaluate(
        AuthenticodeVerificationResult result,
        AuthenticodePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(policy);

        if (!policy.RequireSignature)
            return (true, string.Empty);

        if (!result.IsSignedAndValid)
        {
            return (false, string.IsNullOrWhiteSpace(result.DiagnosticMessage)
                ? "Binary is not authenticode-signed with a valid trusted signature."
                : result.DiagnosticMessage);
        }

        if (result.IsCertificateExpired)
        {
            return (false, "Code-signing certificate is expired.");
        }

        if (!result.IsChainTrusted
            && !string.Equals(result.StatusCode, "Valid", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(result.StatusCode, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Signing certificate chain is not trusted ({result.StatusCode}).");
        }

        if (policy.RequireTimestamp && !result.HasValidTimestamp)
        {
            return (false, "Authenticode policy requires a valid trusted timestamp, which is missing or invalid.");
        }

        if (!string.IsNullOrWhiteSpace(policy.ExpectedSignerSubject))
        {
            var expectedSubj = policy.ExpectedSignerSubject.Trim();
            if (string.IsNullOrWhiteSpace(result.SignerSubject)
                || !result.SignerSubject.Contains(expectedSubj, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Unexpected Authenticode signer subject '{result.SignerSubject ?? "<none>"}' (expected '{expectedSubj}').");
            }
        }

        if (!string.IsNullOrWhiteSpace(policy.ExpectedSignerThumbprint))
        {
            var expectedThumb = policy.ExpectedSignerThumbprint.Trim().Replace(" ", string.Empty);
            var actualThumb = (result.SignerThumbprint ?? string.Empty).Trim().Replace(" ", string.Empty);
            if (string.IsNullOrWhiteSpace(actualThumb)
                || !string.Equals(actualThumb, expectedThumb, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Unexpected Authenticode signer thumbprint '{result.SignerThumbprint ?? "<none>"}' (expected '{expectedThumb}').");
            }
        }

        return (true, string.Empty);
    }
}

public sealed class WindowsAuthenticodeVerifier : IAuthenticodeVerifier
{
    // ASN.1 DER-encoded OID bytes for counter-signature (1.2.840.113549.1.9.6) & RFC3161 (1.3.6.1.4.1.311.3.3.1)
    private static readonly byte[] CounterSignatureOidDer = [0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x09, 0x06];
    private static readonly byte[] Rfc3161TimestampOidDer = [0x06, 0x0A, 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x03, 0x03, 0x01];

    public static WindowsAuthenticodeVerifier Instance { get; } = new();

    private WindowsAuthenticodeVerifier()
    {
    }

    public AuthenticodeVerificationResult VerifyFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new AuthenticodeVerificationResult(
                false,
                null,
                "Update executable was not found for signature verification.",
                StatusCode: "FileNotFound");
        }

        if (!OperatingSystem.IsWindows())
        {
            return new AuthenticodeVerificationResult(
                false,
                null,
                "Windows Authenticode verification is only available on Windows.",
                StatusCode: "UnsupportedPlatform");
        }

        return VerifyWinTrust(filePath);
    }

    [SupportedOSPlatform("windows")]
    private static AuthenticodeVerificationResult VerifyWinTrust(string filePath)
    {
        var fileInfo = new WinTrustFileInfo(filePath);
        var winTrustData = new WinTrustData(fileInfo);
        var actionGuid = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2

        try
        {
            var result = WinVerifyTrust(IntPtr.Zero, ref actionGuid, ref winTrustData);
            string? subject = null;
            string? thumbprint = null;
            var expired = false;
            var chainTrusted = result == 0;
            var hasTimestamp = HasAuthenticodeTimestampMarker(filePath);

            try
            {
                using var cert = X509CertificateLoader.LoadCertificateFromFile(filePath);
                subject = cert.Subject;
                thumbprint = cert.Thumbprint;
                expired = cert.NotAfter.ToUniversalTime() < DateTime.UtcNow || cert.NotBefore.ToUniversalTime() > DateTime.UtcNow;
                if (result == 0)
                {
                    using var chain = new X509Chain();
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    chain.ChainPolicy.VerificationFlags = X509VerificationFlags.IgnoreCertificateAuthorityRevocationUnknown;
                    chainTrusted = chain.Build(cert);
                }
            }
            catch
            {
                // Best-effort cert metadata extraction; WinVerifyTrust remains authoritative.
            }

            if (result == 0)
            {
                return new AuthenticodeVerificationResult(
                    true,
                    subject,
                    "Authenticode signature verified by Windows.",
                    SignerThumbprint: thumbprint,
                    HasValidTimestamp: hasTimestamp,
                    IsChainTrusted: chainTrusted,
                    IsCertificateExpired: expired && !hasTimestamp,
                    StatusCode: "Valid");
            }

            var statusCode = unchecked((uint)result) switch
            {
                0x800B0100 => "NotSigned",
                0x80096010 => "HashMismatch",
                0x800B0101 => "CertificateExpired",
                0x800B0109 or 0x800B010A => "UntrustedChain",
                _ => $"Error_0x{result:X8}"
            };

            return new AuthenticodeVerificationResult(
                false,
                subject,
                $"Windows rejected or could not verify the publisher signature (0x{result:X8}, {statusCode}).",
                SignerThumbprint: thumbprint,
                HasValidTimestamp: hasTimestamp,
                IsChainTrusted: false,
                IsCertificateExpired: expired || unchecked((uint)result) == 0x800B0101,
                StatusCode: statusCode);
        }
        finally
        {
            winTrustData.Dispose();
            fileInfo.Dispose();
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool HasAuthenticodeTimestampMarker(string filePath)
    {
        try
        {
            using var handle = File.OpenRead(filePath);
            uint certCount = 0;
            uint[] indices = Array.Empty<uint>();
            if (!ImageEnumerateCertificates(handle.SafeFileHandle.DangerousGetHandle(), 0x00FF, out certCount, null, 0) || certCount == 0)
                return false;

            indices = new uint[certCount];
            if (!ImageEnumerateCertificates(handle.SafeFileHandle.DangerousGetHandle(), 0x00FF, out certCount, indices, certCount))
                return false;

            foreach (var idx in indices)
            {
                uint size = 0;
                ImageGetCertificateData(handle.SafeFileHandle.DangerousGetHandle(), idx, IntPtr.Zero, ref size);
                if (size is < 8 or > 1_048_576)
                    continue;

                var buf = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (ImageGetCertificateData(handle.SafeFileHandle.DangerousGetHandle(), idx, buf, ref size))
                    {
                        var managed = new byte[size];
                        Marshal.Copy(buf, managed, 0, (int)size);
                        if (managed.AsSpan().IndexOf(CounterSignatureOidDer) >= 0
                            || managed.AsSpan().IndexOf(Rfc3161TimestampOidDer) >= 0)
                        {
                            return true;
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
        }
        catch
        {
            // Timestamp check fails closed if PE certificate inspection throws.
        }
        return false;
    }

    [DllImport("imagehlp.dll", SetLastError = true)]
    private static extern bool ImageEnumerateCertificates(
        IntPtr fileHandle,
        ushort typeFilter,
        out uint certificateCount,
        [Out] uint[]? indices,
        uint indexCount);

    [DllImport("imagehlp.dll", SetLastError = true)]
    private static extern bool ImageGetCertificateData(
        IntPtr fileHandle,
        uint certificateIndex,
        IntPtr certificateBuffer,
        ref uint requiredLength);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo : IDisposable
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;

        public WinTrustFileInfo(string filePath)
        {
            cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>();
            pcwszFilePath = Marshal.StringToCoTaskMemUni(filePath);
            hFile = IntPtr.Zero;
            pgKnownSubject = IntPtr.Zero;
        }

        public void Dispose()
        {
            if (pcwszFilePath != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pcwszFilePath);
                pcwszFilePath = IntPtr.Zero;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData : IDisposable
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;

        public WinTrustData(WinTrustFileInfo fileInfo)
        {
            cbStruct = (uint)Marshal.SizeOf<WinTrustData>();
            pPolicyCallbackData = IntPtr.Zero;
            pSIPClientData = IntPtr.Zero;
            dwUIChoice = 2; // WTD_UI_NONE
            fdwRevocationChecks = 0; // WTD_REVOKE_NONE (respects offline networks while checking chain)
            dwUnionChoice = 1; // WTD_CHOICE_FILE
            pFile = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, pFile, false);
            dwStateAction = 0;
            hWVTStateData = IntPtr.Zero;
            pwszURLReference = IntPtr.Zero;
            dwProvFlags = 0;
            dwUIContext = 0;
            pSignatureSettings = IntPtr.Zero;
        }

        public void Dispose()
        {
            if (pFile != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pFile);
                pFile = IntPtr.Zero;
            }
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WinTrustData pWVTData);
}

public static class ReleaseVersionComparer
{
    public static int Compare(string? left, string? right)
    {
        var l = Parse(left);
        var r = Parse(right);

        var cmp = l.Major.CompareTo(r.Major);
        if (cmp != 0) return cmp;
        cmp = l.Minor.CompareTo(r.Minor);
        if (cmp != 0) return cmp;
        cmp = l.Patch.CompareTo(r.Patch);
        if (cmp != 0) return cmp;
        cmp = l.Build.CompareTo(r.Build);
        if (cmp != 0) return cmp;

        // Release (no prerelease suffix) is newer than any prerelease of the same version.
        if (string.IsNullOrEmpty(l.PreRelease) && !string.IsNullOrEmpty(r.PreRelease)) return 1;
        if (!string.IsNullOrEmpty(l.PreRelease) && string.IsNullOrEmpty(r.PreRelease)) return -1;
        return string.Compare(l.PreRelease, r.PreRelease, StringComparison.OrdinalIgnoreCase);
    }

    private static (int Major, int Minor, int Patch, int Build, string PreRelease) Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (0, 0, 0, 0, string.Empty);

        var trimmed = raw.Trim().TrimStart('v', 'V');
        var plusIdx = trimmed.IndexOf('+');
        if (plusIdx >= 0)
            trimmed = trimmed[..plusIdx];
        var dashIdx = trimmed.IndexOf('-');
        var core = dashIdx >= 0 ? trimmed[..dashIdx] : trimmed;
        var pre = dashIdx >= 0 ? trimmed[(dashIdx + 1)..] : string.Empty;

        var parts = core.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var major = parts.Length > 0 && int.TryParse(parts[0], out var mj) ? mj : 0;
        var minor = parts.Length > 1 && int.TryParse(parts[1], out var mn) ? mn : 0;
        var patch = parts.Length > 2 && int.TryParse(parts[2], out var pt) ? pt : 0;
        // The Host/Controller use a fourth numeric component (1.1.9.1). It must take
        // part in ordering or a 1.1.9.2 fix is reported as "already latest".
        var build = parts.Length > 3 && int.TryParse(parts[3], out var bd) ? bd : 0;
        return (major, minor, patch, build, pre);
    }
}

public sealed class ReleaseUpdateService
{
    private readonly HttpClient _http;
    private readonly IAuthenticodeVerifier _authenticodeVerifier;
    private readonly bool _allowInsecureLoopbackForTesting;

    public ReleaseUpdateService(
        HttpClient httpClient,
        IAuthenticodeVerifier? authenticodeVerifier = null,
        bool allowInsecureLoopbackForTesting = false)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _authenticodeVerifier = authenticodeVerifier ?? WindowsAuthenticodeVerifier.Instance;
        _allowInsecureLoopbackForTesting = allowInsecureLoopbackForTesting;
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        string manifestUrl,
        string currentVersion,
        CancellationToken cancellationToken,
        string? installedPackageSha256 = null,
        bool forceRepair = false)
    {
        if (!TryValidateSecureDownloadUri(manifestUrl, out var uri, out var urlError))
        {
            return new UpdateCheckResult(false, currentVersion, null, null, urlError);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (!string.IsNullOrWhiteSpace(currentVersion))
                request.Headers.TryAddWithoutValidation("X-LeoAccess-Client-Version", currentVersion.Trim());
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    false,
                    currentVersion,
                    null,
                    null,
                    $"Could not check for updates right now (server returned {(int)response.StatusCode}).");
            }

            var manifest = await response.Content.ReadFromJsonAsync<ReleaseManifestDto>(cancellationToken: cancellationToken);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version) || string.IsNullOrWhiteSpace(manifest.DownloadUrl))
            {
                return new UpdateCheckResult(false, currentVersion, null, null, "The update feed did not return a valid version notice.");
            }

            if (int.TryParse(manifest.MinimumOsBuild, out var minBuild)
                && OperatingSystem.IsWindows()
                && Environment.OSVersion.Version.Build < minBuild)
            {
                return new UpdateCheckResult(
                    false,
                    currentVersion,
                    manifest.Version,
                    null,
                    $"Update {manifest.Version} requires Windows build {minBuild} or newer.");
            }

            var newer = ReleaseVersionComparer.Compare(manifest.Version, currentVersion) > 0;
            var sameVersionHashMismatch = string.Equals(manifest.Version?.Trim(), currentVersion.Trim(), StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(installedPackageSha256)
                && !string.IsNullOrWhiteSpace(manifest.Sha256)
                && !string.Equals(installedPackageSha256.Trim(), manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase);
            if (!newer && !forceRepair && !sameVersionHashMismatch)
            {
                return new UpdateCheckResult(
                    false,
                    currentVersion,
                    manifest.Version,
                    manifest,
                    $"You are already using the latest version ({currentVersion}).");
            }

            return new UpdateCheckResult(
                true,
                currentVersion,
                manifest.Version,
                manifest,
                forceRepair
                    ? $"A repair install of {manifest.Version} is ready."
                    : sameVersionHashMismatch
                        ? $"The installed Host package differs from the verified {manifest.Version} package; a repair install is ready."
                        : $"A new version ({manifest.Version}) is ready to download and install.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new UpdateCheckResult(
                false,
                currentVersion,
                null,
                null,
                "Could not reach the update service. Check your internet connection and try again.");
        }
    }

    public sealed record StagedUpdateResult(
        bool Success,
        string Message,
        string? PayloadDirectory,
        string? StagingRoot,
        ReleaseManifestDto? Manifest);

    public async Task<StagedUpdateResult> DownloadAndStageUpdateAsync(
        ReleaseManifestDto manifest,
        string expectedExecutableName,
        IProgress<UpdateProgressInfo>? progress,
        CancellationToken cancellationToken,
        string? alternateExecutableName = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (string.IsNullOrWhiteSpace(expectedExecutableName))
            throw new ArgumentException("Expected executable name is required.", nameof(expectedExecutableName));

        if (!TryValidateSecureDownloadUri(manifest.DownloadUrl, out var downloadUri, out var urlError))
            return new StagedUpdateResult(false, urlError, null, null, manifest);

        if (string.IsNullOrWhiteSpace(manifest.Sha256) || manifest.Sha256.Trim().Length != 64)
            return new StagedUpdateResult(false, "The update metadata is missing a valid SHA-256 verification checksum.", null, null, manifest);

        var stagingRoot = Path.Combine(Path.GetTempPath(), $"LeoAccess-Update-{Guid.NewGuid():N}");
        var zipPath = Path.Combine(stagingRoot, "package.zip");
        var extractDir = Path.Combine(stagingRoot, "extracted");
        try
        {
            Directory.CreateDirectory(stagingRoot);
            Directory.CreateDirectory(extractDir);
            progress?.Report(new UpdateProgressInfo("Downloading", 5, $"Downloading Leo Access {manifest.Version} (0%)..."));
            using (var res = await _http.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                res.EnsureSuccessStatusCode();
                if (manifest.ExpectedBytes > 0 && res.Content.Headers.ContentLength is long length && length != manifest.ExpectedBytes)
                    return new StagedUpdateResult(false, "The downloaded update size did not match the release manifest.", null, null, manifest);
                var totalBytes = res.Content.Headers.ContentLength ?? (manifest.ExpectedBytes > 0 ? manifest.ExpectedBytes : 0L);
                await using var netStream = await res.Content.ReadAsStreamAsync(cancellationToken);
                await using var fs = File.Create(zipPath);
                await CopyWithProgressAsync(netStream, fs, totalBytes, manifest.Version, progress, cancellationToken);
            }

            progress?.Report(new UpdateProgressInfo("VerifyingHash", 65, "Verifying package integrity (SHA-256)..."));
            var actualHash = ComputeSha256Hex(zipPath);
            var expectedHash = manifest.Sha256.Trim().ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(actualHash),
                    System.Text.Encoding.ASCII.GetBytes(expectedHash)))
            {
                return new StagedUpdateResult(false, "The downloaded update failed its integrity check (SHA-256 mismatch) and was discarded safely.", null, null, manifest);
            }

            progress?.Report(new UpdateProgressInfo("Extracting", 78, "Unpacking update files safely..."));
            ExtractZipSafely(zipPath, extractDir);
            var payloadRoot = ResolvePayloadRoot(extractDir, expectedExecutableName, alternateExecutableName);
            var stagedExe = Path.Combine(payloadRoot, expectedExecutableName);
            if (!File.Exists(stagedExe) && !string.IsNullOrWhiteSpace(alternateExecutableName))
                stagedExe = Path.Combine(payloadRoot, alternateExecutableName);
            if (!File.Exists(stagedExe))
                return new StagedUpdateResult(
                    false,
                    $"The update package did not contain {expectedExecutableName}{(string.IsNullOrWhiteSpace(alternateExecutableName) ? string.Empty : $" or {alternateExecutableName}")}.",
                    null,
                    null,
                    manifest);

            progress?.Report(new UpdateProgressInfo("VerifyingSignature", 88, "Verifying publisher signature..."));
            var sig = _authenticodeVerifier.VerifyFile(stagedExe);
            var sigPolicy = new AuthenticodePolicy(
                RequireSignature: manifest.RequireAuthenticodeSignature,
                RequireTimestamp: manifest.RequireTimestamp,
                ExpectedSignerSubject: manifest.ExpectedSignerSubject,
                ExpectedSignerThumbprint: manifest.ExpectedSignerThumbprint);
            var (sigAllowed, sigFailure) = AuthenticodePolicyEvaluator.Evaluate(sig, sigPolicy);
            if (!sigAllowed)
                return new StagedUpdateResult(false, $"The update could not be verified as signed ({sigFailure}).", null, null, manifest);

            progress?.Report(new UpdateProgressInfo("Staged", 95, "Installing and restarting Leo Access..."));
            return new StagedUpdateResult(true, $"Version {manifest.Version} is staged and ready to install.", payloadRoot, stagingRoot, manifest);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            try { if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, true); } catch { }
            return new StagedUpdateResult(false, $"The update could not be downloaded or unpacked cleanly ({ex.Message}).", null, null, manifest);
        }
    }

    public async Task<UpdateApplyResult> DownloadAndApplyUpdateAsync(
        ReleaseManifestDto manifest,
        string targetInstallDir,
        string expectedExecutableName,
        IProgress<UpdateProgressInfo>? progress,
        CancellationToken cancellationToken,
        Action<string>? beforeSwapFaultHook = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (string.IsNullOrWhiteSpace(targetInstallDir))
            throw new ArgumentException("Target install directory is required.", nameof(targetInstallDir));
        if (string.IsNullOrWhiteSpace(expectedExecutableName))
            throw new ArgumentException("Expected executable name is required.", nameof(expectedExecutableName));

        if (!TryValidateSecureDownloadUri(manifest.DownloadUrl, out var downloadUri, out var urlError))
        {
            return new UpdateApplyResult(false, false, false, urlError, null, null);
        }

        if (string.IsNullOrWhiteSpace(manifest.Sha256) || manifest.Sha256.Trim().Length != 64)
        {
            return new UpdateApplyResult(false, false, false, "The update metadata is missing a valid SHA-256 verification checksum.", null, null);
        }

        var fullTargetDir = Path.GetFullPath(targetInstallDir);
        var stagingRoot = Path.Combine(Path.GetTempPath(), $"LeoAccess-Update-{Guid.NewGuid():N}");
        var zipPath = Path.Combine(stagingRoot, "package.zip");
        var extractDir = Path.Combine(stagingRoot, "extracted");
        string? backupDir = null;

        try
        {
            Directory.CreateDirectory(stagingRoot);
            Directory.CreateDirectory(extractDir);

            progress?.Report(new UpdateProgressInfo("Downloading", 5, $"Downloading Leo Access {manifest.Version} (0%)..."));

            using (var res = await _http.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                res.EnsureSuccessStatusCode();
                var totalBytes = res.Content.Headers.ContentLength ?? (manifest.ExpectedBytes > 0 ? manifest.ExpectedBytes : 0L);
                await using var netStream = await res.Content.ReadAsStreamAsync(cancellationToken);
                await using var fs = File.Create(zipPath);
                await CopyWithProgressAsync(netStream, fs, totalBytes, manifest.Version, progress, cancellationToken);
            }

            progress?.Report(new UpdateProgressInfo("VerifyingHash", 65, "Verifying package integrity (SHA-256)..."));

            var actualHash = ComputeSha256Hex(zipPath);
            var expectedHash = manifest.Sha256.Trim().ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(actualHash),
                    System.Text.Encoding.ASCII.GetBytes(expectedHash)))
            {
                return new UpdateApplyResult(
                    false,
                    false,
                    false,
                    "The downloaded update failed its integrity check (SHA-256 mismatch) and was discarded safely.",
                    null,
                    null);
            }

            progress?.Report(new UpdateProgressInfo("Extracting", 75, "Unpacking update files safely..."));
            ExtractZipSafely(zipPath, extractDir);

            var payloadRoot = ResolvePayloadRoot(extractDir, expectedExecutableName);
            var stagedExe = Path.Combine(payloadRoot, expectedExecutableName);
            if (!File.Exists(stagedExe))
            {
                return new UpdateApplyResult(
                    false,
                    false,
                    false,
                    $"The update package did not contain {expectedExecutableName}. Your existing installation was not changed.",
                    null,
                    null);
            }

            progress?.Report(new UpdateProgressInfo("VerifyingSignature", 85, "Verifying publisher signature..."));
            var sig = _authenticodeVerifier.VerifyFile(stagedExe);
            var sigPolicy = new AuthenticodePolicy(
                RequireSignature: manifest.RequireAuthenticodeSignature,
                RequireTimestamp: manifest.RequireTimestamp,
                ExpectedSignerSubject: manifest.ExpectedSignerSubject,
                ExpectedSignerThumbprint: manifest.ExpectedSignerThumbprint);
            var (sigAllowed, sigFailure) = AuthenticodePolicyEvaluator.Evaluate(sig, sigPolicy);
            if (!sigAllowed)
            {
                return new UpdateApplyResult(
                    false,
                    false,
                    false,
                    $"The update could not be verified as signed ({sigFailure}). Your existing version was left untouched.",
                    null,
                    null);
            }

            progress?.Report(new UpdateProgressInfo("Applying", 92, "Installing the new version and backing up the previous one..."));

            var parentDir = Path.GetDirectoryName(fullTargetDir) ?? fullTargetDir;
            Directory.CreateDirectory(parentDir);

            var hadExisting = Directory.Exists(fullTargetDir);
            if (hadExisting)
            {
                backupDir = Path.Combine(parentDir, $"{Path.GetFileName(fullTargetDir)}.backup-{Guid.NewGuid():N}");
                Directory.Move(fullTargetDir, backupDir);
            }

            try
            {
                beforeSwapFaultHook?.Invoke(fullTargetDir);
                CopyDirectoryRecursive(payloadRoot, fullTargetDir);
                progress?.Report(new UpdateProgressInfo("Complete", 100, $"Version {manifest.Version} installed. Restart the application to use it."));
                return new UpdateApplyResult(
                    true,
                    false,
                    true,
                    $"Version {manifest.Version} is ready. Restart the app to finish updating. Your settings and saved computers were preserved.",
                    manifest.Version,
                    backupDir);
            }
            catch
            {
                if (Directory.Exists(fullTargetDir))
                {
                    try { Directory.Delete(fullTargetDir, recursive: true); } catch { }
                }

                if (backupDir is not null && Directory.Exists(backupDir))
                {
                    Directory.Move(backupDir, fullTargetDir);
                }

                return new UpdateApplyResult(
                    false,
                    true,
                    false,
                    "The update couldn't be completed, so your previous version was restored automatically. Your settings are unchanged.",
                    null,
                    null);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            return new UpdateApplyResult(
                false,
                false,
                false,
                $"The update could not be downloaded or unpacked cleanly ({ex.Message}). No changes were made to your installed app.",
                null,
                null);
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingRoot))
                    Directory.Delete(stagingRoot, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private bool TryValidateSecureDownloadUri(string url, out Uri uri, out string error)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed is null)
        {
            uri = null!;
            error = "Enter a valid update URL starting with https://.";
            return false;
        }

        if (parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            uri = parsed;
            error = string.Empty;
            return true;
        }

        if (_allowInsecureLoopbackForTesting
            && parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && parsed.IsLoopback)
        {
            uri = parsed;
            error = string.Empty;
            return true;
        }

        uri = null!;
        error = "For your security, automatic updates require an HTTPS address.";
        return false;
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    private static async Task CopyWithProgressAsync(
        Stream source,
        Stream destination,
        long totalBytes,
        string version,
        IProgress<UpdateProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long downloaded = 0;
        var lastReportedPercent = -1;
        var stopwatch = Stopwatch.StartNew();
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            downloaded += read;

            if (totalBytes > 0)
            {
                var rawPercent = (int)Math.Clamp(downloaded * 100L / totalBytes, 0, 100);
                var mappedPercent = 5 + (int)Math.Round(rawPercent * 0.55); // 5% .. 60% during download
                if (rawPercent != lastReportedPercent)
                {
                    lastReportedPercent = rawPercent;
                    var seconds = Math.Max(0.1, stopwatch.Elapsed.TotalSeconds);
                    var bytesPerSecond = downloaded / seconds;
                    var speedMb = bytesPerSecond / (1024d * 1024d);
                    var remainingSeconds = bytesPerSecond > 0
                        ? (long)Math.Ceiling(Math.Max(0L, totalBytes - downloaded) / bytesPerSecond)
                        : 0L;
                    progress?.Report(new UpdateProgressInfo(
                        "Downloading",
                        mappedPercent,
                        $"Downloading Leo Access {version}{Environment.NewLine}" +
                        $"{FormatMegabytes(downloaded)} / {FormatMegabytes(totalBytes)}  ({rawPercent}%){Environment.NewLine}" +
                        $"Download speed: {speedMb:F1} MB/s  ·  Time remaining: {remainingSeconds} sec"));
                }
            }
        }
        await destination.FlushAsync(cancellationToken);
        if (lastReportedPercent < 100)
        {
            progress?.Report(new UpdateProgressInfo(
                "Downloading",
                60,
                $"Downloaded Leo Access {version} (100%). Verifying..."));
        }
    }

    private static string FormatMegabytes(long bytes) =>
        $"{bytes / (1024d * 1024d):0.0} MB";

    private static void ExtractZipSafely(string zipPath, string destinationDir)
    {
        var fullDestRoot = Path.GetFullPath(destinationDir);
        if (!fullDestRoot.EndsWith(Path.DirectorySeparatorChar))
            fullDestRoot += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName))
                continue;

            var targetPath = Path.GetFullPath(Path.Combine(fullDestRoot, entry.FullName));
            if (!targetPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Update package contains an unsafe relative path.");

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);

            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static string ResolvePayloadRoot(string extractDir, string expectedExecutableName, string? alternateExecutableName = null)
    {
        if (File.Exists(Path.Combine(extractDir, expectedExecutableName)))
            return extractDir;

        var match = Directory.GetFiles(extractDir, expectedExecutableName, SearchOption.AllDirectories).FirstOrDefault();
        if (match is not null)
            return Path.GetDirectoryName(match)!;

        if (!string.IsNullOrWhiteSpace(alternateExecutableName))
        {
            if (File.Exists(Path.Combine(extractDir, alternateExecutableName)))
                return extractDir;

            var alternate = Directory.GetFiles(extractDir, alternateExecutableName, SearchOption.AllDirectories).FirstOrDefault();
            if (alternate is not null)
                return Path.GetDirectoryName(alternate)!;
        }

        return extractDir;
    }

    private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var dir in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, dir);
            Directory.CreateDirectory(Path.Combine(targetDir, rel));
        }

        foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            var dst = Path.Combine(targetDir, rel);
            var parent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);
            File.Copy(file, dst, overwrite: true);
        }
    }
}
