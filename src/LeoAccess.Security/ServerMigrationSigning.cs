using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using LeoAccess.Contracts.Configuration;

namespace LeoAccess.Security;

public static class ServerMigrationSignatureAlgorithms
{
    public const string EcdsaP256Sha256 = "ECDSA-P256-SHA256";
}

public sealed record ServerMigrationVerificationResult(bool IsValid, string Error, string? KeyId = null);

public interface IServerMigrationSignatureVerifier
{
    ServerMigrationVerificationResult Verify(SignedServerConfigDto? config, DateTimeOffset now);
}

/// <summary>
/// Public migration-signing keys pinned into Controller and Host builds.
/// The private key is provisioned only on the backend and must never be committed.
/// </summary>
public static class ServerMigrationTrust
{
    public const string CurrentKeyId = "ef4a515ae832ea6ae49876a3f49b4be30272ebb70177188d8387e770e186a08d";
    public const string CurrentPublicKeyBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAElxG4w/BmQO0244HpTEnUy8VgTqnFv6IhGS7BBN7qWFPwhMkNoPzGCvvinTVABz+Qm665y1+0Mvk1qLKIAB4r9g==";

    public static IReadOnlyDictionary<string, string> PinnedKeys { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [CurrentKeyId] = CurrentPublicKeyBase64
        };
}

public sealed class ServerMigrationSignatureVerifier : IServerMigrationSignatureVerifier
{
    public static readonly TimeSpan AllowedClockSkew = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MaximumLifetime = TimeSpan.FromMinutes(10);

    private readonly IReadOnlyDictionary<string, string> _publicKeys;

    public static ServerMigrationSignatureVerifier Default { get; } = new(ServerMigrationTrust.PinnedKeys);

    public ServerMigrationSignatureVerifier(IReadOnlyDictionary<string, string> publicKeys)
    {
        ArgumentNullException.ThrowIfNull(publicKeys);
        _publicKeys = publicKeys;
    }

    public ServerMigrationVerificationResult Verify(SignedServerConfigDto? config, DateTimeOffset now)
    {
        if (config is null)
            return new(false, "The server migration payload is missing.");
        if (!string.Equals(
                config.SignatureAlgorithm,
                ServerMigrationSignatureAlgorithms.EcdsaP256Sha256,
                StringComparison.Ordinal))
        {
            return new(false, "The server migration signature algorithm is missing or unsupported.");
        }
        if (string.IsNullOrWhiteSpace(config.KeyId)
            || !_publicKeys.TryGetValue(config.KeyId, out var publicKeyBase64)
            || string.IsNullOrWhiteSpace(publicKeyBase64))
        {
            return new(false, "The server migration signing key is not pinned.", config.KeyId);
        }
        if (string.IsNullOrWhiteSpace(config.SignatureBase64))
            return new(false, "The server migration signature is missing.", config.KeyId);
        if (config.ConfigVersion <= 0)
            return new(false, "The server migration config version is invalid.", config.KeyId);
        if (config.IssuedAtUtc == default)
            return new(false, "The server migration issue time is missing.", config.KeyId);
        if (config.IssuedAtUtc > now + AllowedClockSkew)
            return new(false, "The server migration issue time is in the future.", config.KeyId);
        if (config.ExpiresAtUtc is not { } expiresAt)
            return new(false, "The server migration expiry is missing.", config.KeyId);
        if (expiresAt <= config.IssuedAtUtc)
            return new(false, "The server migration expiry is invalid.", config.KeyId);
        if (expiresAt - config.IssuedAtUtc > MaximumLifetime)
            return new(false, "The server migration validity window is too long.", config.KeyId);
        if (now > expiresAt + AllowedClockSkew)
            return new(false, "The server migration signature has expired.", config.KeyId);

        byte[] signature;
        byte[] publicKey;
        try
        {
            signature = Convert.FromBase64String(config.SignatureBase64);
            publicKey = Convert.FromBase64String(publicKeyBase64);
        }
        catch (FormatException)
        {
            return new(false, "The server migration signature or pinned key is not valid Base64.", config.KeyId);
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(publicKey, out _);
            var payload = Encoding.UTF8.GetBytes(ServerMigrationSignature.ComputeCanonicalPayload(config));
            var verified = ecdsa.VerifyData(
                payload,
                signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return verified
                ? new(true, string.Empty, config.KeyId)
                : new(false, "The server migration signature does not match the payload.", config.KeyId);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return new(false, "The server migration signature could not be verified.", config.KeyId);
        }
    }
}

public static class ServerMigrationSignature
{
    public static string ComputeCanonicalPayload(SignedServerConfigDto config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var builder = new StringBuilder(256);
        Append(builder, config.SignatureAlgorithm);
        Append(builder, config.KeyId);
        Append(builder, config.ActiveBackendBaseUrl);
        Append(builder, config.ReplacementBackendBaseUrl);
        Append(builder, config.MigrationStatus);
        Append(builder, config.ConfigVersion.ToString(CultureInfo.InvariantCulture));
        Append(builder, config.IssuedAtUtc.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        Append(builder, config.ExpiresAtUtc?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        return builder.ToString();
    }

    public static string Sign(SignedServerConfigDto config, ECDsa privateKey)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(privateKey);

        var payload = Encoding.UTF8.GetBytes(ComputeCanonicalPayload(config));
        var signature = privateKey.SignData(
            payload,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return Convert.ToBase64String(signature);
    }

    public static string ComputeKeyId(ReadOnlySpan<byte> subjectPublicKeyInfo) =>
        Convert.ToHexString(SHA256.HashData(subjectPublicKeyInfo)).ToLowerInvariant();

    private static void Append(StringBuilder builder, string? value)
    {
        var text = value ?? string.Empty;
        builder.Append(text.Length.ToString(CultureInfo.InvariantCulture));
        builder.Append(':');
        builder.Append(text);
        builder.Append('\n');
    }
}

public static class ServerMigrationTargetPolicy
{
    public static bool TryValidate(
        string? rawUrl,
        bool allowHttpLoopback,
        bool requireDnsHostName,
        out string normalizedUrl,
        out string error)
    {
        normalizedUrl = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawUrl)
            || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            error = "The migration target is not a valid absolute URL.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !string.IsNullOrEmpty(uri.AbsolutePath.TrimEnd('/')))
        {
            error = "The migration target must contain only scheme, host, and optional port.";
            return false;
        }

        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            if (!allowHttpLoopback || !uri.IsLoopback)
            {
                error = "The migration target must use HTTPS (HTTP is allowed only for loopback testing).";
                return false;
            }

            normalizedUrl = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
            return true;
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            error = "The migration target must use HTTPS.";
            return false;
        }

        var host = uri.IdnHost.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(host) || IsDisallowedHostName(host))
        {
            error = "The migration target uses a loopback, private, link-local, reserved, or metadata host.";
            return false;
        }

        if (requireDnsHostName && IPAddress.TryParse(host, out _))
        {
            error = "The migration target must use a DNS hostname, not a raw IP address.";
            return false;
        }

        normalizedUrl = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return true;
    }

    public static bool IsDisallowedHostName(string host)
    {
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (normalized is "localhost" or "metadata" or "metadata.google.internal" or "instance-data"
            || normalized.EndsWith(".localhost", StringComparison.Ordinal))
        {
            return true;
        }

        return IPAddress.TryParse(normalized, out var address) && IsPrivateOrReserved(address);
    }

    public static bool IsPrivateOrReserved(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
                return true;
            if (address.Equals(IPAddress.IPv6Loopback))
                return true;

            var v6 = address.GetAddressBytes();
            // IPv6 unique-local fc00::/7 and the deprecated site-local fec0::/10.
            if ((v6[0] & 0xFE) == 0xFC || (v6[0] == 0xFE && (v6[1] & 0xC0) == 0xC0))
                return true;
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily != AddressFamily.InterNetwork || bytes.Length != 4)
            return false;

        return bytes[0] switch
        {
            0 => true,
            10 => true,
            100 when bytes[1] is >= 64 and <= 127 => true,
            127 => true,
            169 when bytes[1] == 254 => true,
            172 when bytes[1] is >= 16 and <= 31 => true,
            192 when bytes[1] == 168 => true,
            224 => true,
            240 => true,
            _ => false
        };
    }
}

public static class ServerMigrationApplyPolicy
{
    public static bool TryValidate(
        SignedServerConfigDto? migration,
        IServerMigrationSignatureVerifier verifier,
        DateTimeOffset now,
        long lastAppliedConfigVersion,
        bool allowHttpLoopback,
        out string targetUrl,
        out string error)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        targetUrl = string.Empty;
        error = string.Empty;

        if (migration is null
            || !string.Equals(migration.MigrationStatus, "Active", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(migration.ActiveBackendBaseUrl))
        {
            error = "No active server migration is available.";
            return false;
        }

        if (migration.ConfigVersion <= lastAppliedConfigVersion)
        {
            error = "The server migration config version was already applied (replay).";
            return false;
        }

        var verification = verifier.Verify(migration, now);
        if (!verification.IsValid)
        {
            error = verification.Error;
            return false;
        }

        return ServerMigrationTargetPolicy.TryValidate(
            migration.ActiveBackendBaseUrl,
            allowHttpLoopback,
            requireDnsHostName: true,
            out targetUrl,
            out error);
    }
}
