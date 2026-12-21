using System.Security.Cryptography;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Security;
using Xunit;

namespace LeoAccess.Security.Tests;

public sealed class ServerMigrationSecurityTests
{
    [Fact]
    public void ValidEcdsaSignature_IsAccepted()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var config = CreateSignedConfig(key, DateTimeOffset.UtcNow);
        var verifier = CreateVerifier(key);

        var result = verifier.Verify(config, DateTimeOffset.UtcNow);

        Assert.True(result.IsValid, result.Error);
        Assert.Equal(ServerMigrationSignature.ComputeKeyId(key.ExportSubjectPublicKeyInfo()), result.KeyId);
    }

    [Theory]
    [InlineData("https://rdp-next.example.com/evil")]
    [InlineData("http://rdp-next.example.com")]
    [InlineData("https://132.145.31.227")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://localhost")]
    [InlineData("https://metadata.google.internal")]
    [InlineData("https://user:pass@rdp-next.example.com")]
    [InlineData("https://rdp-next.example.com?x=1")]
    public void UnsafeMigrationTargets_AreRejected(string target)
    {
        Assert.False(ServerMigrationTargetPolicy.TryValidate(
            target,
            allowHttpLoopback: false,
            requireDnsHostName: true,
            out _,
            out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void SafeMigrationTarget_IsAccepted()
    {
        Assert.True(ServerMigrationTargetPolicy.TryValidate(
            "https://rdp-next.example.com",
            allowHttpLoopback: false,
            requireDnsHostName: true,
            out var normalized,
            out _));
        Assert.Equal("https://rdp-next.example.com", normalized);
    }

    [Fact]
    public void LoopbackHttp_IsAcceptedOnlyForExplicitDevelopmentPolicy()
    {
        Assert.True(ServerMigrationTargetPolicy.TryValidate(
            "http://localhost:5099",
            allowHttpLoopback: true,
            requireDnsHostName: true,
            out var normalized,
            out _));
        Assert.Equal("http://localhost:5099", normalized);

        Assert.False(ServerMigrationTargetPolicy.TryValidate(
            "http://localhost:5099",
            allowHttpLoopback: false,
            requireDnsHostName: true,
            out _,
            out _));
    }

    [Fact]
    public void TamperedPayloadProperties_AreRejected()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var config = CreateSignedConfig(key, DateTimeOffset.UtcNow);
        var verifier = CreateVerifier(key);

        Assert.False(verifier.Verify(config with { ActiveBackendBaseUrl = "https://evil.example" }, DateTimeOffset.UtcNow).IsValid);
        Assert.False(verifier.Verify(config with { ReplacementBackendBaseUrl = "https://evil.example" }, DateTimeOffset.UtcNow).IsValid);
        Assert.False(verifier.Verify(config with { MigrationStatus = "Staged" }, DateTimeOffset.UtcNow).IsValid);
        Assert.False(verifier.Verify(config with { ConfigVersion = config.ConfigVersion + 1 }, DateTimeOffset.UtcNow).IsValid);
        Assert.False(verifier.Verify(config with { IssuedAtUtc = config.IssuedAtUtc.AddSeconds(1) }, DateTimeOffset.UtcNow).IsValid);
        Assert.False(verifier.Verify(config with { ExpiresAtUtc = config.ExpiresAtUtc!.Value.AddSeconds(1) }, DateTimeOffset.UtcNow).IsValid);
        Assert.False(verifier.Verify(config with { KeyId = "unknown" }, DateTimeOffset.UtcNow).IsValid);
        Assert.False(verifier.Verify(config with { SignatureAlgorithm = "HMAC-SHA256" }, DateTimeOffset.UtcNow).IsValid);
    }

    [Fact]
    public void LegacyOrArbitrarySignature_IsRejected()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var config = CreateSignedConfig(key, DateTimeOffset.UtcNow);
        var verifier = CreateVerifier(key);

        var legacy = config with
        {
            SignatureAlgorithm = string.Empty,
            KeyId = string.Empty,
            SignatureBase64 = "bm90LWEtc2lnbmF0dXJl"
        };
        Assert.False(verifier.Verify(legacy, DateTimeOffset.UtcNow).IsValid);
        Assert.False(verifier.Verify(config with { SignatureBase64 = "bm90LWEtc2lnbmF0dXJl" }, DateTimeOffset.UtcNow).IsValid);
    }

    [Fact]
    public void WrongPinnedKey_IsRejected()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var config = CreateSignedConfig(signingKey, DateTimeOffset.UtcNow);
        var verifier = CreateVerifier(otherKey);

        Assert.False(verifier.Verify(config, DateTimeOffset.UtcNow).IsValid);
    }

    [Fact]
    public void ExpiredFutureAndOversizedValidityWindows_AreRejected()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = DateTimeOffset.UtcNow;
        var config = CreateSignedConfig(key, now);
        var verifier = CreateVerifier(key);

        Assert.False(verifier.Verify(config, now.AddMinutes(10)).IsValid);
        Assert.False(verifier.Verify(config with { IssuedAtUtc = now.AddMinutes(5) }, now).IsValid);
        Assert.False(verifier.Verify(config with { ExpiresAtUtc = config.IssuedAtUtc.AddMinutes(11) }, now).IsValid);
    }

    [Fact]
    public void ApplyPolicy_RequiresActiveStatus_ValidSignature_AndSafeTarget()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var config = CreateSignedConfig(key, DateTimeOffset.UtcNow);
        var verifier = CreateVerifier(key);

        Assert.True(ServerMigrationApplyPolicy.TryValidate(
            config,
            verifier,
            DateTimeOffset.UtcNow,
            lastAppliedConfigVersion: 0,
            allowHttpLoopback: false,
            out var target,
            out var error), error);
        Assert.Equal("https://rdp-next.example.com", target);

        Assert.False(ServerMigrationApplyPolicy.TryValidate(
            config,
            verifier,
            DateTimeOffset.UtcNow,
            lastAppliedConfigVersion: config.ConfigVersion,
            allowHttpLoopback: false,
            out _,
            out _));

        Assert.False(ServerMigrationApplyPolicy.TryValidate(
            config with { MigrationStatus = "Staged" },
            verifier,
            DateTimeOffset.UtcNow,
            lastAppliedConfigVersion: 0,
            allowHttpLoopback: false,
            out _,
            out _));
        Assert.False(ServerMigrationApplyPolicy.TryValidate(
            config with { ActiveBackendBaseUrl = "https://132.145.31.227" },
            verifier,
            DateTimeOffset.UtcNow,
            lastAppliedConfigVersion: 0,
            allowHttpLoopback: false,
            out _,
            out _));
    }

    private static SignedServerConfigDto CreateSignedConfig(ECDsa key, DateTimeOffset issuedAt)
    {
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var keyId = ServerMigrationSignature.ComputeKeyId(publicKey);
        var unsigned = new SignedServerConfigDto(
            "https://rdp-next.example.com",
            "https://rdp-next.example.com",
            "Active",
            ConfigVersion: 7,
            issuedAt,
            SignatureBase64: string.Empty,
            SignatureAlgorithm: ServerMigrationSignatureAlgorithms.EcdsaP256Sha256,
            KeyId: keyId,
            ExpiresAtUtc: issuedAt.AddMinutes(2));

        return unsigned with { SignatureBase64 = ServerMigrationSignature.Sign(unsigned, key) };
    }

    private static ServerMigrationSignatureVerifier CreateVerifier(ECDsa key) =>
        new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [ServerMigrationSignature.ComputeKeyId(key.ExportSubjectPublicKeyInfo())] =
                Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())
        });
}
