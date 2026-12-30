using System.Security.Cryptography;
using System.Text.Json;

namespace LeoAccess.Windows;

/// <summary>
/// Verifies the complete framework-dependent secure-desktop helper payload before it
/// is copied into the SYSTEM-owned ProgramData helper directory. The manifest is
/// signed with a dedicated ECDSA release key; every file, length and SHA-256 is
/// checked so replacing a neighbouring DLL cannot obtain SYSTEM execution.
/// </summary>
public static class HelperPayloadTrust
{
    public const string ManifestFileName = "helper-payload-manifest.json";
    public const string SignatureFileName = "helper-payload-manifest.sig";

    // Rotate by adding the new SPKI public key here and keeping the old key until
    // every Host has moved to a payload signed by the new key.
    private static readonly string[] TrustedPublicKeys =
    [
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE6TNsfBS7ADi2iO60lAG6BmvMFeDsmPuWUIaZ36+Kghc79AGB0ay9MDPYB5b5zH1dZmq1hAknZjYmaoQBgTZ8vQ=="
    ];

    public static bool TryVerifyDirectory(string directory, out string version, out string detail)
    {
        version = string.Empty;
        detail = string.Empty;
        try
        {
            var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var manifestPath = Path.Combine(root, ManifestFileName);
            var signaturePath = Path.Combine(root, SignatureFileName);
            if (!File.Exists(manifestPath) || !File.Exists(signaturePath))
            {
                detail = "helper payload manifest or signature is missing";
                return false;
            }

            var manifestBytes = File.ReadAllBytes(manifestPath);
            byte[] signature;
            try
            {
                signature = Convert.FromBase64String(File.ReadAllText(signaturePath).Trim());
            }
            catch
            {
                detail = "helper payload signature is not valid base64";
                return false;
            }

            if (!VerifySignature(manifestBytes, signature))
            {
                detail = "helper payload manifest signature is invalid";
                return false;
            }

            var manifest = JsonSerializer.Deserialize<HelperManifest>(
                manifestBytes,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (manifest is null
                || string.IsNullOrWhiteSpace(manifest.Version)
                || manifest.Version.Length > 64
                || manifest.Files is null
                || manifest.Files.Count == 0)
            {
                detail = "helper payload manifest is empty or malformed";
                return false;
            }

            var expected = new Dictionary<string, HelperFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in manifest.Files)
            {
                if (string.IsNullOrWhiteSpace(file.RelativePath) || file.Length < 0 || !IsValidSha256(file.Sha256))
                {
                    detail = "helper payload manifest contains an invalid entry";
                    return false;
                }

                var normalized = file.RelativePath.Replace('\\', '/');
                if (normalized.StartsWith('/')
                    || normalized.Contains("../", StringComparison.Ordinal)
                    || normalized.Contains("/..", StringComparison.Ordinal)
                    || normalized.Contains(":", StringComparison.Ordinal)
                    || !expected.TryAdd(normalized, file))
                {
                    detail = "helper payload manifest contains an unsafe or duplicate path";
                    return false;
                }
            }

            var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (string.Equals(relative, ManifestFileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(relative, SignatureFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!expected.TryGetValue(relative, out var entry))
                {
                    detail = $"helper payload contains an unexpected file: {relative}";
                    return false;
                }

                if (SecureDesktopClientTrust.HasReparsePointInPath(path))
                {
                    detail = $"helper payload contains a reparse point: {relative}";
                    return false;
                }

                var info = new FileInfo(path);
                if (info.Length != entry.Length
                    || !string.Equals(
                        SecureDesktopClientTrust.ComputeSha256(path),
                        entry.Sha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    detail = $"helper payload file failed verification: {relative}";
                    return false;
                }

                actual.Add(relative);
            }

            if (actual.Count != expected.Count)
            {
                var missing = expected.Keys.FirstOrDefault(key => !actual.Contains(key));
                detail = missing is null
                    ? "helper payload file set does not match the manifest"
                    : $"helper payload is missing a file: {missing}";
                return false;
            }

            version = manifest.Version.Trim();
            detail = "ok";
            return true;
        }
        catch (Exception ex)
        {
            detail = $"helper payload verification failed: {ex.Message}";
            return false;
        }
    }

    public static bool TryVerifyDirectoryAt(
        string directory,
        IReadOnlyList<string> publicKeys,
        out string version,
        out string detail)
    {
        version = string.Empty;
        detail = string.Empty;
        if (publicKeys.Count == 0)
        {
            detail = "no trusted helper signing keys are configured";
            return false;
        }

        try
        {
            var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var manifestBytes = File.ReadAllBytes(Path.Combine(root, ManifestFileName));
            var signature = Convert.FromBase64String(
                File.ReadAllText(Path.Combine(root, SignatureFileName)).Trim());
            if (!VerifySignature(manifestBytes, signature, publicKeys))
            {
                detail = "helper payload manifest signature is invalid";
                return false;
            }

            var manifest = JsonSerializer.Deserialize<HelperManifest>(
                manifestBytes,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (manifest is null
                || string.IsNullOrWhiteSpace(manifest.Version)
                || manifest.Version.Length > 64
                || manifest.Files is null
                || manifest.Files.Count == 0)
            {
                detail = "helper payload manifest is empty or malformed";
                return false;
            }

            var expected = new Dictionary<string, HelperFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in manifest.Files)
            {
                if (string.IsNullOrWhiteSpace(file.RelativePath) || file.Length < 0 || !IsValidSha256(file.Sha256))
                {
                    detail = "helper payload manifest contains an invalid entry";
                    return false;
                }

                var normalized = file.RelativePath.Replace('\\', '/');
                if (normalized.StartsWith('/')
                    || normalized.Contains("../", StringComparison.Ordinal)
                    || normalized.Contains("/..", StringComparison.Ordinal)
                    || normalized.Contains(":", StringComparison.Ordinal)
                    || !expected.TryAdd(normalized, file))
                {
                    detail = "helper payload manifest contains an unsafe or duplicate path";
                    return false;
                }
            }

            var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (string.Equals(relative, ManifestFileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(relative, SignatureFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!expected.TryGetValue(relative, out var entry))
                {
                    detail = $"helper payload contains an unexpected file: {relative}";
                    return false;
                }

                if (SecureDesktopClientTrust.HasReparsePointInPath(path))
                {
                    detail = $"helper payload contains a reparse point: {relative}";
                    return false;
                }

                var info = new FileInfo(path);
                if (info.Length != entry.Length
                    || !string.Equals(
                        SecureDesktopClientTrust.ComputeSha256(path),
                        entry.Sha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    detail = $"helper payload file failed verification: {relative}";
                    return false;
                }

                actual.Add(relative);
            }

            if (actual.Count != expected.Count)
            {
                var missing = expected.Keys.FirstOrDefault(key => !actual.Contains(key));
                detail = missing is null
                    ? "helper payload file set does not match the manifest"
                    : $"helper payload is missing a file: {missing}";
                return false;
            }

            version = manifest.Version.Trim();
            detail = "ok";
            return true;
        }
        catch (Exception ex)
        {
            detail = $"helper payload verification failed: {ex.Message}";
            return false;
        }
    }

    public static bool IsValidVersion(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 64
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or '+');

    private static bool VerifySignature(byte[] data, byte[] signature) =>
        VerifySignature(data, signature, TrustedPublicKeys);

    private static bool VerifySignature(byte[] data, byte[] signature, IReadOnlyList<string> keys)
    {
        foreach (var key in keys)
        {
            try
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key), out _);
                if (ecdsa.VerifyData(
                        data,
                        signature,
                        HashAlgorithmName.SHA256,
                        DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                {
                    return true;
                }
            }
            catch
            {
                // Try the next trusted key.
            }
        }

        return false;
    }

    private static bool IsValidSha256(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private sealed class HelperManifest
    {
        public string Version { get; set; } = string.Empty;
        public string? GeneratedAtUtc { get; set; }
        public List<HelperFile> Files { get; set; } = [];
    }

    private sealed class HelperFile
    {
        public string RelativePath { get; set; } = string.Empty;
        public long Length { get; set; }
        public string Sha256 { get; set; } = string.Empty;
    }
}
