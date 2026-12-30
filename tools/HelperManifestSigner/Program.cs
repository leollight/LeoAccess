using System.Security.Cryptography;
using System.Text.Json;

if (args.Length < 4)
{
    Console.Error.WriteLine("usage: HelperManifestSigner <directory> <version> <private-key-pem> <output-directory>");
    return 2;
}

var directory = Path.GetFullPath(args[0]);
var version = args[1].Trim();
var keyPath = Path.GetFullPath(args[2]);
var outputDirectory = Path.GetFullPath(args[3]);
if (!Directory.Exists(directory))
{
    Console.Error.WriteLine("helper directory not found: " + directory);
    return 2;
}
if (!File.Exists(keyPath))
{
    Console.Error.WriteLine("helper signing key not found: " + keyPath);
    return 2;
}

var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
    .Select(path => new
    {
        FullPath = path,
        RelativePath = Path.GetRelativePath(directory, path).Replace('\\', '/')
    })
    .Where(file => !string.Equals(file.RelativePath, "helper-payload-manifest.json", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(file.RelativePath, "helper-payload-manifest.sig", StringComparison.OrdinalIgnoreCase))
    .OrderBy(file => file.RelativePath, StringComparer.Ordinal)
    .Select(file => new HelperFile(
        file.RelativePath,
        new FileInfo(file.FullPath).Length,
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file.FullPath))).ToLowerInvariant()))
    .ToList();

var manifest = new HelperManifest(version, DateTimeOffset.UtcNow.ToString("O"), files);
var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web));
var manifestPath = Path.Combine(outputDirectory, "helper-payload-manifest.json");
var signaturePath = Path.Combine(outputDirectory, "helper-payload-manifest.sig");
Directory.CreateDirectory(outputDirectory);
File.WriteAllText(manifestPath, json);

using var ecdsa = ECDsa.Create();
ecdsa.ImportFromPem(File.ReadAllText(keyPath));
var signature = ecdsa.SignData(
    System.Text.Encoding.UTF8.GetBytes(json),
    HashAlgorithmName.SHA256,
    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
File.WriteAllText(signaturePath, Convert.ToBase64String(signature));
Console.WriteLine($"manifest={manifestPath}");
Console.WriteLine($"signature={signaturePath}");
Console.WriteLine($"files={files.Count}");
return 0;

internal sealed record HelperManifest(string Version, string GeneratedAtUtc, IReadOnlyList<HelperFile> Files);
internal sealed record HelperFile(string RelativePath, long Length, string Sha256);
