using System.Security.Cryptography;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LeoAccess.Backend.Configuration;

/// <summary>
/// Dedicated ECDSA P-256 key used only for server-migration signatures.
/// The private key is loaded from the backend environment and is never shipped to clients.
/// </summary>
public sealed class ServerMigrationSigningKey : IDisposable
{
    public const string DefaultFileName = "server-migration-signing.key";

    private readonly ECDsa? _privateKey;

    private ServerMigrationSigningKey(ECDsa? privateKey, string keyId, string publicKeyBase64)
    {
        _privateKey = privateKey;
        KeyId = keyId;
        PublicKeyBase64 = publicKeyBase64;
    }

    public bool IsAvailable => _privateKey is not null;
    public string KeyId { get; }
    public string PublicKeyBase64 { get; }

    public string Sign(SignedServerConfigDto config)
    {
        if (_privateKey is null)
            throw new InvalidOperationException("The server migration signing key is not provisioned.");
        return ServerMigrationSignature.Sign(config, _privateKey);
    }

    public static ServerMigrationSigningKey LoadOrCreate(
        IConfiguration configuration,
        IHostEnvironment environment,
        ILogger<ServerMigrationSigningKey> logger)
    {
        var path = ResolveKeyPath(configuration, environment);
        if (File.Exists(path))
            return Load(path, logger);

        if (!environment.IsDevelopment())
        {
            logger.LogWarning(
                "Server migration signing is disabled: the migration private key is missing at {Path}. " +
                "Provision a dedicated ECDSA P-256 key with Security:ServerMigrationSigningKeyPath or " +
                "SERVER_MIGRATION_SIGNING_KEY_PATH.",
                path);
            return new ServerMigrationSigningKey(null, string.Empty, string.Empty);
        }

        try
        {
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory))
                    Directory.CreateDirectory(directory);

                var pem = key.ExportPkcs8PrivateKeyPem();
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(pem);
                }

                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(
                        path,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                logger.LogWarning(
                    "Generated a development-only server migration signing key at {Path}. " +
                    "Pin its public key in Controller/Host builds before using migration in shared environments.",
                    path);
                return FromKey(key);
            }
            catch
            {
                key.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            logger.LogError(ex, "Could not create the server migration signing key at {Path}.", path);
            return new ServerMigrationSigningKey(null, string.Empty, string.Empty);
        }
    }

    private static ServerMigrationSigningKey Load(string path, ILogger logger)
    {
        try
        {
            var pem = File.ReadAllText(path);
            var key = ECDsa.Create();
            try
            {
                key.ImportFromPem(pem);
                if (key.KeySize != 256 || key.ExportParameters(includePrivateParameters: true).D is null)
                    throw new CryptographicException("The key is not an ECDSA P-256 private key.");

                logger.LogInformation("Loaded the dedicated server migration signing key from {Path}.", path);
                return FromKey(key);
            }
            catch
            {
                key.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            logger.LogError(ex, "The server migration signing key at {Path} is unreadable or invalid.", path);
            return new ServerMigrationSigningKey(null, string.Empty, string.Empty);
        }
    }

    private static ServerMigrationSigningKey FromKey(ECDsa key)
    {
        var publicKeyBase64 = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var keyId = ServerMigrationSignature.ComputeKeyId(key.ExportSubjectPublicKeyInfo());
        return new ServerMigrationSigningKey(key, keyId, publicKeyBase64);
    }

    private static string ResolveKeyPath(IConfiguration configuration, IHostEnvironment environment)
    {
        var configured = configuration["Security:ServerMigrationSigningKeyPath"]
            ?? Environment.GetEnvironmentVariable("SERVER_MIGRATION_SIGNING_KEY_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured.Trim(), environment.ContentRootPath);

        return Path.Combine(environment.ContentRootPath, "App_Data", DefaultFileName);
    }

    public void Dispose() => _privateKey?.Dispose();
}
