using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LeoAccess.Windows;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class HelperPayloadTrustTests
{
    [Fact]
    public void SignedPayload_VerifiesEveryFile_AndRejectsTampering()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-helper-trust-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            File.WriteAllText(Path.Combine(root, "LeoAccess.Host.Agent.exe"), "host");
            File.WriteAllText(Path.Combine(root, "LeoAccess.Host.Agent.dll"), "managed");
            WriteSignedManifest(root, key, "1.3.102");

            Assert.True(
                HelperPayloadTrust.TryVerifyDirectoryAt(
                    root,
                    [Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())],
                    out var version,
                    out var detail),
                detail);
            Assert.Equal("1.3.102", version);

            File.WriteAllText(Path.Combine(root, "LeoAccess.Host.Agent.dll"), "tampered");
            Assert.False(HelperPayloadTrust.TryVerifyDirectoryAt(
                root,
                [Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())],
                out _,
                out var tamperedDetail));
            Assert.Contains("failed verification", tamperedDetail);

            File.WriteAllText(Path.Combine(root, "LeoAccess.Host.Agent.dll"), "managed");
            File.WriteAllText(Path.Combine(root, "extra.dll"), "extra");
            Assert.False(HelperPayloadTrust.TryVerifyDirectoryAt(
                root,
                [Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())],
                out _,
                out var extraDetail));
            Assert.Contains("unexpected file", extraDetail);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MissingSignature_AndInvalidSignature_AreRejected()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-helper-trust-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            File.WriteAllText(Path.Combine(root, "LeoAccess.Host.Agent.exe"), "host");
            WriteSignedManifest(root, key, "1.3.102");
            File.Delete(Path.Combine(root, HelperPayloadTrust.SignatureFileName));
            Assert.False(HelperPayloadTrust.TryVerifyDirectory(root, out _, out _));

            WriteSignedManifest(root, key, "1.3.102");
            File.WriteAllText(Path.Combine(root, HelperPayloadTrust.SignatureFileName), "not-base64");
            Assert.False(HelperPayloadTrust.TryVerifyDirectory(root, out _, out _));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void WriteSignedManifest(string root, ECDsa key, string version)
    {
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith(HelperPayloadTrust.ManifestFileName, StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(HelperPayloadTrust.SignatureFileName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => new
            {
                relativePath = Path.GetRelativePath(root, path).Replace('\\', '/'),
                length = new FileInfo(path).Length,
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()
            })
            .ToList();
        var json = JsonSerializer.Serialize(new
        {
            version,
            generatedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            files
        });
        File.WriteAllText(Path.Combine(root, HelperPayloadTrust.ManifestFileName), json);
        var signature = key.SignData(
            Encoding.UTF8.GetBytes(json),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        File.WriteAllText(
            Path.Combine(root, HelperPayloadTrust.SignatureFileName),
            Convert.ToBase64String(signature));
    }
}
