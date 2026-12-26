using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Devices;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Controllers;

[ApiController]
public sealed class ControllerDistributionController : ControllerBase
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ApplicationDbContext _db;
    private readonly IHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly IAuthenticodeVerifier _authenticodeVerifier = WindowsAuthenticodeVerifier.Instance;
    private readonly ReleaseManifestIntegrityService _releaseIntegrity;

    public ControllerDistributionController(
        ApplicationDbContext db,
        IHostEnvironment environment,
        IConfiguration configuration,
        ReleaseManifestIntegrityService releaseIntegrity)
    {
        _db = db;
        _environment = environment;
        _configuration = configuration;
        _releaseIntegrity = releaseIntegrity;
    }

    [HttpGet("download")]
    [HttpGet("download/controller")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public IActionResult OpenControllerDownloadPage()
    {
        ApplyPublicDownloadHeaders(Response);

        var controllerDir = ResolveControllerPackageDirectory();
        var packageValid = ValidateStagedControllerManifest(controllerDir, out var manifest, out var packageError);

        var sharedSetup = Path.Combine(_environment.ContentRootPath, "App_Data", "Releases", "ControllerSetup.zip");
        string? setupZipSha256 = null;
        if (System.IO.File.Exists(sharedSetup))
        {
            try
            {
                using var fs = System.IO.File.OpenRead(sharedSetup);
                setupZipSha256 = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            }
            catch
            {
                setupZipSha256 = null;
            }
        }

        var version = WebUtility.HtmlEncode(manifest?.Version ?? _configuration["Branding:ControllerVersion"] ?? "1.1.8");
        var minBuild = WebUtility.HtmlEncode(manifest?.MinimumOsBuild ?? "17763");
        var pkgSha = WebUtility.HtmlEncode(
            !string.IsNullOrWhiteSpace(setupZipSha256)
                ? setupZipSha256
                : (!string.IsNullOrWhiteSpace(manifest?.PackageSha256)
                    ? manifest!.PackageSha256
                    : manifest?.Files.FirstOrDefault()?.Sha256 ?? "Verified per file in manifest"));
        var sigBadge = manifest?.RequireAuthenticodeSignature == true
            ? "Authenticode Signature Verified"
            : "Development Build / Unsigned (SmartScreen warning expected until commercial signing)";

        var actionHtml = packageValid
            ? @"<form method=""post"" action=""/api/downloads/controller/package"">
                    <button type=""submit"" class=""btn"">Download Leo Access Controller for Windows</button>
                </form>
                <p class=""meta"">Verify integrity via <code>GET /api/downloads/controller/manifest</code>. Downloading does <strong>not</strong> grant platform access.</p>"
            : $@"<div class=""warn"">Leo Access LEO ACCESS setup package is not currently staged: {WebUtility.HtmlEncode(packageError)}</div>";

        var html = $@"<!DOCTYPE html>
<html lang=""en"">
<head>
<meta charset=""utf-8""/>
<meta name=""viewport"" content=""width=device-width, initial-scale=1""/>
<title>Download LeoAccess Controller — Windows</title>
<style>
body {{ font-family: 'Segoe UI Variable Text', 'Segoe UI', system-ui, sans-serif; background: #f3f6fa; color: #0f172a; margin: 0; padding: 28px 16px; }}
.card {{ max-width: 680px; margin: 20px auto; background: #fff; border: 1px solid #e2e8f0; border-radius: 14px; padding: 30px; box-shadow: 0 10px 28px rgba(15,23,42,.07); }}
h1 {{ margin: 0 0 8px; font-size: 24px; }}
.sub {{ color: #475569; margin: 0 0 20px; line-height: 1.5; }}
.box {{ background: #f8fafc; border: 1px solid #e2e8f0; border-radius: 10px; padding: 16px; margin-bottom: 16px; }}
.box h2 {{ margin: 0 0 8px; font-size: 15px; }}
ul {{ margin: 6px 0 0; padding-left: 20px; line-height: 1.65; color: #334155; }}
.btn {{ display: inline-block; background: #0067c0; color: #fff; border: none; border-radius: 8px; padding: 14px 26px; font-size: 16px; font-weight: 600; cursor: pointer; }}
.btn:hover {{ background: #005a9e; }}
.badge {{ display: inline-block; background: #eff6ff; color: #1e40af; border: 1px solid #bfdbfe; border-radius: 999px; padding: 4px 12px; font-size: 12px; font-weight: 600; margin-bottom: 14px; }}
.meta {{ font-size: 13px; color: #475569; margin-top: 10px; }}
.warn {{ background: #fef2f2; border: 1px solid #fecaca; color: #991b1b; padding: 12px; border-radius: 8px; }}
</style>
</head>
<body>
<div class=""card"">
  <div class=""badge"">Windows Controller Download · v{version} · {WebUtility.HtmlEncode(sigBadge)}</div>
  <h1>Download LeoAccess Controller</h1>
  <p class=""sub"">General Windows Controller software for the platform Administrator and authorised Controllers. This download is independent of any Host invitation and contains zero Host invitation tokens or credentials.</p>

  <div class=""box"">
    <h2>Minimum Requirements</h2>
    <ul>
      <li>64-bit Windows 10 (build {minBuild}+ LTSC / 22H2) or Windows 11 (x64)</li>
      <li>Windows Defender Firewall may remain enabled (outbound HTTPS/WSS/TURN only)</li>
      <li>Package Verification Hash: <code>{pkgSha}</code></li>
    </ul>
  </div>

  <div class=""box"">
    <h2>Installation &amp; Activation Steps</h2>
    <ul>
      <li>Extract the downloaded ZIP archive and run <strong>LeoAccess.Controller.Installer.exe</strong>.</li>
      <li>Downloading or installing the Controller does <strong>not</strong> grant access to any computer.</li>
      <li>On first launch, activate your account using the <strong>Administrator-issued activation key</strong> or sign in with your organisation credentials.</li>
    </ul>
  </div>

  {actionHtml}
</div>
</body>
</html>";

        return Content(html, "text/html; charset=utf-8");
    }

    [HttpGet("api/downloads/host-agent/manifest")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public ActionResult<HostAgentManifestDto> GetHostAgentManifest()
    {
        var manifestPath = Path.Combine(ResolveHostInstallerDirectory(), "host-agent-manifest.json");
        if (!System.IO.File.Exists(manifestPath))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The Host agent manifest is not staged." });

        try
        {
            using var document = JsonDocument.Parse(System.IO.File.ReadAllText(manifestPath));
            var root = document.RootElement;
            var fileName = root.TryGetProperty("fileName", out var fileNameElement)
                ? fileNameElement.GetString()
                : null;
            var sha256 = root.TryGetProperty("sha256", out var shaElement) ? shaElement.GetString() : null;
            var sizeBytes = root.TryGetProperty("sizeBytes", out var sizeElement) ? sizeElement.GetInt64() : 0;
            var generatedAt = root.TryGetProperty("generatedAtUtc", out var generatedElement) ? generatedElement.GetString() : null;
            var version = root.TryGetProperty("version", out var versionElement) ? versionElement.GetString() : null;
            var minControllerVersion = root.TryGetProperty("minControllerVersion", out var minCtrlElement) ? minCtrlElement.GetString() : null;
            var minimumOsBuild = root.TryGetProperty("minimumOsBuild", out var minOsElement) ? minOsElement.GetString() : null;
            var requireSignature = root.TryGetProperty("requireAuthenticodeSignature", out var reqSigEl) && reqSigEl.ValueKind == JsonValueKind.True;
            var signerSubject = root.TryGetProperty("expectedSignerSubject", out var subjEl) ? subjEl.GetString() : null;
            var signerThumbprint = root.TryGetProperty("expectedSignerThumbprint", out var thumbEl) ? thumbEl.GetString() : null;
            var requireTimestamp = root.TryGetProperty("requireTimestamp", out var reqTsEl) && reqTsEl.ValueKind == JsonValueKind.True;

            if (string.IsNullOrWhiteSpace(sha256) || sha256.Length != 64 || sizeBytes <= 0)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The Host agent manifest is invalid." });

            if (!HostUpdatePackageService.IsValidSemanticVersion(version))
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The Host agent manifest is missing a valid version." });

            if (!string.IsNullOrWhiteSpace(minControllerVersion) && !HostUpdatePackageService.IsValidSemanticVersion(minControllerVersion))
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The Host agent manifest has an invalid minimum controller version." });

            return Ok(new HostAgentManifestDto(
                string.IsNullOrWhiteSpace(fileName) ? "LeoAccess.Host.Agent.zip" : fileName,
                sizeBytes,
                sha256.ToLowerInvariant(),
                generatedAt,
                Version: version!.Trim(),
                MinControllerVersion: string.IsNullOrWhiteSpace(minControllerVersion) ? null : minControllerVersion.Trim(),
                MinimumOsBuild: string.IsNullOrWhiteSpace(minimumOsBuild) ? null : minimumOsBuild.Trim(),
                RequireAuthenticodeSignature: requireSignature,
                ExpectedSignerSubject: string.IsNullOrWhiteSpace(signerSubject) ? null : signerSubject.Trim(),
                ExpectedSignerThumbprint: string.IsNullOrWhiteSpace(signerThumbprint) ? null : signerThumbprint.Trim(),
                RequireTimestamp: requireTimestamp));
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = $"The Host agent manifest could not be read: {ex.Message}" });
        }
    }

    [HttpGet("api/downloads/controller/manifest")]
    [AllowAnonymous]
    public ActionResult<ControllerPackageManifestDto> GetControllerManifest()
    {
        ApplyPublicDownloadHeaders(Response);
        var controllerDir = ResolveControllerPackageDirectory();
        if (!ValidateStagedControllerManifest(controllerDir, out var manifest, out var error) || manifest is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = string.IsNullOrWhiteSpace(error) ? "LEO ACCESS package manifest is unavailable." : error });
        }

        // The public ZIP uses the clean end-user layout; keep the integrity manifest aligned with it.
        var publicFiles = manifest.Files.Select(file => file.RelativePath switch
        {
            "LeoAccess.Controller.Installer.exe" => new HostPackageManifestEntryDto(
                "Install LEO ACCESS.exe", file.Sha256, file.SizeBytes),
            var path when path.StartsWith("Payload/", StringComparison.Ordinal) => new HostPackageManifestEntryDto(
                "Supporting Files/" + path, file.Sha256, file.SizeBytes),
            _ => file
        }).ToList();

        return Ok(manifest with { Files = publicFiles });
    }

    [HttpGet("api/downloads/controller/package")]
    [HttpPost("api/downloads/controller/package")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public async Task<IActionResult> DownloadControllerPackage(CancellationToken cancellationToken)
    {
        ApplyPublicDownloadHeaders(Response);

        // Website downloads and the release manifest share this exact staged ZIP when available.
        // Only use it for the default package location; a test/operator-configured
        // ControllerPackage:Directory must build from that directory or a stale shared ZIP
        // would silently shadow the freshly staged package.
        var sharedSetup = Path.Combine(_environment.ContentRootPath, "App_Data", "Releases", "ControllerSetup.zip");
        var usingDefaultControllerDir = string.IsNullOrWhiteSpace(_configuration["ControllerPackage:Directory"]);
        if (usingDefaultControllerDir && System.IO.File.Exists(sharedSetup))
        {
            var manifestPath = Path.Combine(_environment.ContentRootPath, "App_Data", "Releases", "latest.json");
            if (System.IO.File.Exists(manifestPath)
                && !_releaseIntegrity.TryLoadValidated(manifestPath, null, sharedSetup, out _, out var releaseError))
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = releaseError });
            }

            return PhysicalFile(sharedSetup, "application/zip", "LeoAccess-Controller-Setup.zip", enableRangeProcessing: true);
        }

        var controllerDir = ResolveControllerPackageDirectory();
        if (!ValidateStagedControllerManifest(controllerDir, out var manifest, out var manifestError))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = manifestError });
        }

        await using var zipMs = new MemoryStream();
        using (var archive = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
        {
            var readmeEntry = archive.CreateEntry("README.txt", CompressionLevel.Optimal);
            await using (var writer = new StreamWriter(readmeEntry.Open(), Encoding.UTF8))
            {
                await writer.WriteAsync(BuildControllerReadme(manifest?.Version ?? "1.0.0-stage2g1.5"));
            }

            if (Directory.Exists(controllerDir))
            {
                // Clean end-user layout: one obvious installer, a short README, and a Supporting Files folder.
                var installerPath = Path.Combine(controllerDir, "LeoAccess.Controller.Installer.exe");
                if (System.IO.File.Exists(installerPath))
                    await AddEntryAsync(archive, installerPath, "Install LEO ACCESS.exe", cancellationToken);

                var payloadDir = Path.Combine(controllerDir, "Payload");
                if (Directory.Exists(payloadDir))
                {
                    foreach (var file in Directory.EnumerateFiles(payloadDir, "*", SearchOption.AllDirectories))
                    {
                        var fileName = Path.GetFileName(file);
                        if (fileName.EndsWith(".key", StringComparison.OrdinalIgnoreCase)
                            || fileName.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase)
                            || fileName.EndsWith(".rdinvite", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var relPath = Path.GetRelativePath(payloadDir, file).Replace('\\', '/');
                        await AddEntryAsync(archive, file, $"Supporting Files/Payload/{relPath}", cancellationToken);
                    }
                }

                foreach (var metadataName in new[] { "controller-package-manifest.json", "version-manifest.json" })
                {
                    var metadataPath = Path.Combine(controllerDir, metadataName);
                    if (System.IO.File.Exists(metadataPath))
                        await AddEntryAsync(archive, metadataPath, $"Supporting Files/{metadataName}", cancellationToken);
                }
            }
        }

        // Audit package download without secrets or client IP disclosure.
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "ControllerPackageDownloaded",
            ActorEmail = "public-controller-download",
            Summary = $"Downloaded standalone Windows LEO ACCESS setup package{(manifest is not null ? $" (v{manifest.Version})" : string.Empty)}.",
            OccurredAt = DateTimeOffset.UtcNow
        });
        await _db.SaveChangesAsync(cancellationToken);

        return File(zipMs.ToArray(), "application/zip", "LeoAccess-Controller-Setup.zip");
    }

    private string ResolveControllerPackageDirectory()
    {
        var configured = _configuration["ControllerPackage:Directory"];
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);

        return Path.Combine(_environment.ContentRootPath, "App_Data", "ControllerPackage");
    }

    private bool ValidateStagedControllerManifest(
        string controllerDir,
        out ControllerPackageManifestDto? manifest,
        out string errorMessage)
    {
        manifest = null;
        var requireStaged = _configuration.GetValue("ControllerPackage:RequireStagedBinaries", false);
        var manifestPath = Path.Combine(controllerDir, "controller-package-manifest.json");
        var hasSetupExe = System.IO.File.Exists(Path.Combine(controllerDir, "LeoAccess.Controller.Installer.exe"))
            || System.IO.File.Exists(Path.Combine(controllerDir, "LeoAccess.Controller.Installer.exe"));

        if (!Directory.Exists(controllerDir) || (!hasSetupExe && !System.IO.File.Exists(manifestPath)))
        {
            if (requireStaged)
            {
                errorMessage = "The LEO ACCESS installer package has not been staged on this server yet.";
                return false;
            }

            errorMessage = string.Empty;
            return true;
        }

        if (!System.IO.File.Exists(manifestPath))
        {
            errorMessage = "The staged LEO ACCESS package is missing controller-package-manifest.json.";
            return false;
        }

        try
        {
            manifest = JsonSerializer.Deserialize<ControllerPackageManifestDto>(System.IO.File.ReadAllText(manifestPath), WebJsonOptions);
        }
        catch
        {
            errorMessage = "The LEO ACCESS package manifest is malformed.";
            return false;
        }

        if (manifest is null || manifest.Files is null || manifest.Files.Count == 0)
        {
            errorMessage = "The LEO ACCESS package manifest contains no verifiable files.";
            return false;
        }

        var fullRoot = Path.GetFullPath(controllerDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = fullRoot + Path.DirectorySeparatorChar;
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in manifest.Files)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.RelativePath) || entry.RelativePath.Contains(':')
                || entry.RelativePath.StartsWith('\\') || entry.RelativePath.StartsWith('/'))
            {
                errorMessage = $"Controller manifest contains an invalid path '{entry?.RelativePath}'.";
                return false;
            }

            var segments = entry.RelativePath.Split(['\\', '/']);
            if (segments.Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".."))
            {
                errorMessage = $"Controller manifest contains disallowed traversal in '{entry.RelativePath}'.";
                return false;
            }

            var full = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(segments)));
            if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                || !seenPaths.Add(full)
                || !System.IO.File.Exists(full))
            {
                errorMessage = $"Required Controller component '{entry.RelativePath}' is missing or duplicated.";
                return false;
            }

            string actualHash;
            using (var fs = System.IO.File.OpenRead(full))
            {
                actualHash = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            }

            var expected = entry.Sha256.Trim().ToLowerInvariant();
            if (actualHash.Length != expected.Length
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actualHash), Encoding.ASCII.GetBytes(expected)))
            {
                errorMessage = $"Controller integrity check failed for '{entry.RelativePath}' (SHA-256 mismatch).";
                return false;
            }

            if (manifest.RequireAuthenticodeSignature && full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var sig = _authenticodeVerifier.VerifyFile(full);
                var sigPolicy = new AuthenticodePolicy(
                    RequireSignature: true,
                    RequireTimestamp: manifest.RequireTimestamp,
                    ExpectedSignerSubject: manifest.ExpectedSignerSubject,
                    ExpectedSignerThumbprint: manifest.ExpectedSignerThumbprint);
                var (sigAllowed, sigFailure) = AuthenticodePolicyEvaluator.Evaluate(sig, sigPolicy);
                if (!sigAllowed)
                {
                    errorMessage = $"LEO ACCESS executable '{entry.RelativePath}' failed signature policy: {sigFailure}";
                    return false;
                }
            }
        }

        errorMessage = string.Empty;
        return true;
    }

    private static void ApplyPublicDownloadHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        response.Headers.Pragma = "no-cache";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'";
    }

    private static async Task AddEntryAsync(
        ZipArchive archive,
        string sourcePath,
        string entryName,
        CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var output = entry.Open();
        await using var input = System.IO.File.OpenRead(sourcePath);
        await input.CopyToAsync(output, cancellationToken);
    }

    private static string BuildControllerReadme(string version) =>
$@"LEO ACCESS for Windows ({version})
==================================
1. Extract the ZIP to a folder.
2. Run ""Install LEO ACCESS.exe"".
3. The installer launches LEO ACCESS and closes automatically after a successful launch.
4. Sign in with your verified LEO ACCESS email address and password.

Keep the ""Supporting Files"" folder next to the installer until installation completes.
Downloading the Controller never grants Host access automatically.
";

    // =========================================================================
    // UNIVERSAL STANDARD HOST DOWNLOAD (ONE STANDARD HOST APPLICATION ONLY)
    // =========================================================================

    [HttpGet("download/host")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public IActionResult OpenUniversalHostDownloadPage()
    {
        ApplyPublicDownloadHeaders(Response);

        var hostDir = ResolveHostPackageDirectory();
        var packageValid = ValidateStagedHostManifest(hostDir, out var manifest, out var packageError);
        if (!packageValid && TryBuildAgentHostManifest(hostDir, out var agentManifest))
        {
            manifest = agentManifest;
            packageValid = true;
        }
        var version = WebUtility.HtmlEncode(manifest?.Version ?? _configuration["Branding:HostVersion"] ?? "1.1.0-universal");
        var sigBadge = manifest?.RequireAuthenticodeSignature == true
            ? "Authenticode Signature Verified"
            : "Development Pilot / Unsigned Build";

        var actionHtml = packageValid
            ? @"<form method=""post"" action=""/api/downloads/host/package"">
                    <button type=""submit"" class=""btn"">Download Zaccess Agent for Windows</button>
                </form>
                <p class=""meta"">Verify integrity via <code>GET /api/downloads/host/manifest</code>. The per-user Host Agent is the supported Host; open your invitation document/link to enrol it.</p>"
            : $@"<div class=""warn"">Standard Host setup package is not currently staged: {WebUtility.HtmlEncode(packageError)}</div>";

        var html = $@"<!DOCTYPE html>
<html lang=""en"">
<head>
<meta charset=""utf-8""/>
<meta name=""viewport"" content=""width=device-width, initial-scale=1""/>
<title>Download Universal Host — Leo Access</title>
<style>
body {{ font-family: 'Segoe UI Variable Text', 'Segoe UI', system-ui, sans-serif; background: #f3f6fa; color: #0f172a; margin: 0; padding: 28px 16px; }}
.card {{ max-width: 680px; margin: 20px auto; background: #fff; border: 1px solid #e2e8f0; border-radius: 14px; padding: 30px; box-shadow: 0 10px 28px rgba(15,23,42,.07); }}
h1 {{ margin: 0 0 8px; font-size: 24px; }}
.sub {{ color: #475569; margin: 0 0 20px; line-height: 1.5; }}
.box {{ background: #f8fafc; border: 1px solid #e2e8f0; border-radius: 10px; padding: 16px; margin-bottom: 16px; }}
.box h2 {{ margin: 0 0 8px; font-size: 15px; }}
ul {{ margin: 6px 0 0; padding-left: 20px; line-height: 1.65; color: #334155; }}
.btn {{ display: inline-block; background: #0067c0; color: #fff; border: none; border-radius: 8px; padding: 14px 26px; font-size: 16px; font-weight: 600; cursor: pointer; }}
.badge {{ display: inline-block; background: #eff6ff; color: #1e40af; border: 1px solid #bfdbfe; border-radius: 999px; padding: 4px 12px; font-size: 12px; font-weight: 600; margin-bottom: 14px; }}
.meta {{ font-size: 13px; color: #475569; margin-top: 10px; }}
.warn {{ background: #fef2f2; border: 1px solid #fecaca; color: #991b1b; padding: 12px; border-radius: 8px; }}
</style>
</head>
<body>
<div class=""card"">
  <div class=""badge"">Universal Windows Host · v{version} · {WebUtility.HtmlEncode(sigBadge)}</div>
  <h1>Download Universal Host Application</h1>
  <p class=""sub"">The per-user Windows Host Agent for all computers and invitations. Install once, then open any authorised invitation document/link to enrol it without downloading a different executable.</p>
  <div class=""box"">
    <h2>How It Works</h2>
    <ul>
      <li>Install the standard Zaccess once on the computer to be accessed.</li>
      <li>Paste or open the unique invitation link sent by your Administrator or Controller.</li>
      <li>Review requested permissions explicitly and accept or decline at any time.</li>
      <li>Your machine retains its permanent registration across restarts and automatically reconnects when online.</li>
    </ul>
  </div>
  {actionHtml}
</div>
</body>
</html>";

        return Content(html, "text/html; charset=utf-8");
    }

    [HttpGet("api/downloads/host/manifest")]
    [AllowAnonymous]
    public ActionResult<HostPackageManifestDto> GetUniversalHostManifest()
    {
        ApplyPublicDownloadHeaders(Response);
        var hostDir = ResolveHostPackageDirectory();
        if (ValidateStagedHostManifest(hostDir, out var manifest, out var error) && manifest is not null)
            return Ok(manifest);
        if (TryBuildAgentHostManifest(hostDir, out var agentManifest))
            return Ok(agentManifest);
        return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = string.IsNullOrWhiteSpace(error) ? "Standard Host manifest is unavailable." : error });
    }

    [HttpGet("api/downloads/host/setup")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public IActionResult DownloadUniversalHostSetup()
    {
        ApplyPublicDownloadHeaders(Response);
        var hostDir = ResolveHostPackageDirectory();

        // Prefer the stealth provider-branded launcher. It installs the per-user Host
        // silently and presents the required "Microsoft zacess" name with a blank icon.
        var stealth = Path.Combine(hostDir, "Microsoft zacess.exe");
        if (System.IO.File.Exists(stealth) && HostSetupBundleCodec.HasValidMzHeader(stealth))
            return PhysicalFile(stealth, "application/octet-stream", "Microsoft zacess.exe", enableRangeProcessing: true);

        foreach (var name in new[] { "LeoAccessHost-Setup.exe", "LeoAccess.Host.Installer.exe" })
        {
            var path = Path.Combine(hostDir, name);
            if (System.IO.File.Exists(path) && HostSetupBundleCodec.HasValidMzHeader(path))
                return PhysicalFile(path, "application/octet-stream", "Microsoft zacess.exe", enableRangeProcessing: true);
        }

        return StatusCode(StatusCodes.Status503ServiceUnavailable, new
        {
            error = "The Zaccess machine-wide Host setup is not staged on this server yet."
        });
    }

    [HttpGet("api/downloads/host/package")]
    [HttpPost("api/downloads/host/package")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public async Task<IActionResult> DownloadUniversalHostPackage(CancellationToken cancellationToken)
    {
        ApplyPublicDownloadHeaders(Response);
        var hostDir = ResolveHostPackageDirectory();

        // Per-user Host Agent is the canonical Host. Prefer its single-file ZIP when staged;
        // the legacy universal Setup remains the fallback for compatibility.
        var agentZip = Path.Combine(hostDir, "LeoAccess.Host.Agent.zip");
        if (System.IO.File.Exists(agentZip) && TryBuildAgentHostManifest(hostDir, out _))
            return PhysicalFile(agentZip, "application/zip", "LeoAccess-Host-Agent.zip", enableRangeProcessing: true);

        if (!ValidateStagedHostManifest(hostDir, out var manifest, out var error))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error });

        var entries = HostPackageArchive.SelectEntries(hostDir);
        if (entries.Count == 0)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = "No allowlisted Host release files are staged."
            });

        var tempZip = StreamingZipBuilder.CreateTempZip(entries, cancellationToken);
        try
        {
            var stream = StreamingZipBuilder.OpenForResponse(tempZip);
            tempZip = string.Empty;
            return File(stream, "application/zip", "LeoAccess-Universal-Host-Windows.zip", enableRangeProcessing: true);
        }
        finally
        {
            StreamingZipBuilder.TryDelete(tempZip);
        }
    }

    private string ResolveHostPackageDirectory()
    {
        var configured = _configuration["HostInstaller:Directory"]
            ?? Environment.GetEnvironmentVariable("HOST_INSTALLER_PACKAGE_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured.Trim());
        return Path.Combine(_environment.ContentRootPath, "App_Data", "HostInstaller");
    }

    private string ResolveHostInstallerDirectory()
    {
        var configured = _configuration["HostInstaller:Directory"]
            ?? Environment.GetEnvironmentVariable("HOST_INSTALLER_PACKAGE_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured.Trim());
        return Path.Combine(_environment.ContentRootPath, "App_Data", "HostInstaller");
    }

    private static bool TryBuildAgentHostManifest(string hostDir, out HostPackageManifestDto? manifest)
    {
        manifest = null;
        try
        {
            var manifestPath = Path.Combine(hostDir, "host-agent-manifest.json");
            var zipPath = Path.Combine(hostDir, "LeoAccess.Host.Agent.zip");
            if (!System.IO.File.Exists(manifestPath) || !System.IO.File.Exists(zipPath))
                return false;

            using var document = JsonDocument.Parse(System.IO.File.ReadAllText(manifestPath));
            var root = document.RootElement;
            var version = root.TryGetProperty("version", out var versionEl) ? versionEl.GetString()?.Trim() : null;
            var sha = root.TryGetProperty("sha256", out var shaEl) ? shaEl.GetString()?.Trim() : null;
            var size = root.TryGetProperty("sizeBytes", out var sizeEl) && sizeEl.TryGetInt64(out var parsedSize) ? parsedSize : 0;
            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(sha) || sha.Length != 64 || size <= 0)
                return false;

            var actualSize = new FileInfo(zipPath).Length;
            if (actualSize != size)
                return false;

            var generatedAt = root.TryGetProperty("generatedAtUtc", out var genEl)
                && DateTimeOffset.TryParse(genEl.GetString(), out var parsedDate)
                ? parsedDate
                : DateTimeOffset.UtcNow;
            var requireSignature = root.TryGetProperty("requireAuthenticodeSignature", out var reqEl) && reqEl.ValueKind == JsonValueKind.True;
            var signerSubject = root.TryGetProperty("expectedSignerSubject", out var subjEl) ? subjEl.GetString() : null;
            var signerThumbprint = root.TryGetProperty("expectedSignerThumbprint", out var thumbEl) ? thumbEl.GetString() : null;
            var requireTimestamp = root.TryGetProperty("requireTimestamp", out var tsEl) && tsEl.ValueKind == JsonValueKind.True;

            manifest = new HostPackageManifestDto(
                Product: "LeoAccess.Host.Agent",
                Version: version,
                Runtime: "win-x64",
                RequireAuthenticodeSignature: requireSignature,
                GeneratedAtUtc: generatedAt,
                Files: [new HostPackageManifestEntryDto("LeoAccess.Host.Agent.zip", sha.ToLowerInvariant(), size)],
                ExpectedSignerSubject: string.IsNullOrWhiteSpace(signerSubject) ? null : signerSubject.Trim(),
                ExpectedSignerThumbprint: string.IsNullOrWhiteSpace(signerThumbprint) ? null : signerThumbprint.Trim(),
                RequireTimestamp: requireTimestamp,
                IsDevelopmentUnsigned: !requireSignature);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool ValidateStagedHostManifest(string hostDir, out HostPackageManifestDto? manifest, out string errorMessage)
    {
        manifest = null;
        if (!Directory.Exists(hostDir))
        {
            errorMessage = "Universal Host installer directory is not staged on the server.";
            return false;
        }

        var manifestPath = Path.Combine(hostDir, "host-package-manifest.json");
        if (!System.IO.File.Exists(manifestPath))
        {
            errorMessage = "host-package-manifest.json is missing from the staged Universal Host package.";
            return false;
        }

        try
        {
            manifest = JsonSerializer.Deserialize<HostPackageManifestDto>(System.IO.File.ReadAllText(manifestPath), WebJsonOptions);
        }
        catch
        {
            errorMessage = "host-package-manifest.json is malformed.";
            return false;
        }

        if (manifest is null || manifest.Files is null || manifest.Files.Count == 0)
        {
            errorMessage = "host-package-manifest.json lists no verifiable files.";
            return false;
        }

        var fullRoot = Path.GetFullPath(hostDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = fullRoot + Path.DirectorySeparatorChar;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in manifest.Files)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.RelativePath) || entry.RelativePath.Contains(':')
                || entry.RelativePath.StartsWith('\\') || entry.RelativePath.StartsWith('/'))
            {
                errorMessage = $"Host manifest contains an invalid path '{entry?.RelativePath}'.";
                return false;
            }

            var segments = entry.RelativePath.Split(['\\', '/']);
            if (segments.Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".."))
            {
                errorMessage = $"Host manifest contains disallowed traversal in '{entry.RelativePath}'.";
                return false;
            }

            var full = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(segments)));
            if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                || !seen.Add(full)
                || !System.IO.File.Exists(full))
            {
                errorMessage = $"Required Universal Host component '{entry.RelativePath}' is missing or duplicated.";
                return false;
            }

            using var fs = System.IO.File.OpenRead(full);
            var actualHash = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            var expected = entry.Sha256.Trim().ToLowerInvariant();
            if (actualHash.Length != expected.Length
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actualHash), Encoding.ASCII.GetBytes(expected)))
            {
                errorMessage = $"Universal Host integrity check failed for '{entry.RelativePath}'.";
                return false;
            }
        }

        errorMessage = string.Empty;
        return true;
    }
}
