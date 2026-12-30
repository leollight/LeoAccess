using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using LeoAccess.Backend.Configuration;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Updates;
using LeoAccess.Security;

namespace LeoAccess.Backend.Controllers;

/// <summary>
/// Single authoritative release feed shared by the website and the installed application updater,
/// plus authenticated host-agent update endpoints for online and reconnecting hosts.
/// </summary>
[ApiController]
public sealed class UpdatesController : ControllerBase
{
    private const string ReleaseRelativePath = "App_Data/Releases/latest.json";
    private const string SafeChannelReleaseRelativePath = "App_Data/Releases/latest-safe.json";
    private const string MinimumSafeAutoUpdateClientVersion = "1.1.7";
    private const string MinimumHeaderGatedClientVersion = "1.1.8";
    private const string UpdateZipRelativePath = "App_Data/Releases/ControllerUpdate.zip";
    private const string InstallerZipRelativePath = "App_Data/Releases/ControllerSetup.zip";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IWebHostEnvironment _environment;
    private readonly RelayOptions _relayOptions;
    private readonly HostUpdatePackageService _hostPackages;
    private readonly ControlPlaneNotifier _notifier;
    private readonly ReleaseManifestIntegrityService _releaseIntegrity;

    public UpdatesController(
        IWebHostEnvironment environment,
        RelayOptions relayOptions,
        HostUpdatePackageService hostPackages,
        ControlPlaneNotifier notifier,
        ReleaseManifestIntegrityService releaseIntegrity)
    {
        _environment = environment;
        _relayOptions = relayOptions;
        _hostPackages = hostPackages;
        _notifier = notifier;
        _releaseIntegrity = releaseIntegrity;
    }

    [AllowAnonymous]
    [HttpGet("api/updates/latest")]
    [HttpHead("api/updates/latest")]
    public ActionResult<ReleaseManifestDto> Latest()
    {
        ApplyFeedHeaders();
        var clientVersion = Request.Headers["X-LeoAccess-Client-Version"].FirstOrDefault()
            ?? Request.Query["clientVersion"].FirstOrDefault();

        // Only opt-in clients advertising >= 1.1.8 receive the safe v2 feed when present;
        // unheadered/legacy 1.1.6 installations remain isolated on latest.json (1.1.6).
        var canUseSafeChannel = !string.IsNullOrWhiteSpace(clientVersion)
            && ReleaseVersionComparer.Compare(clientVersion.Trim(), MinimumHeaderGatedClientVersion) >= 0;
        var updatePackagePath = Path.Combine(_environment.ContentRootPath, UpdateZipRelativePath);
        var installerPackagePath = Path.Combine(_environment.ContentRootPath, InstallerZipRelativePath);
        ReleaseManifestDto? manifest = null;
        var feedError = string.Empty;

        if (canUseSafeChannel)
        {
            _releaseIntegrity.TryLoadValidated(
                Path.Combine(_environment.ContentRootPath, SafeChannelReleaseRelativePath),
                updatePackagePath,
                installerPackagePath,
                out manifest,
                out _);
        }

        if (manifest is null)
        {
            _releaseIntegrity.TryLoadValidated(
                Path.Combine(_environment.ContentRootPath, ReleaseRelativePath),
                updatePackagePath,
                installerPackagePath,
                out manifest,
                out feedError);
        }

        if (manifest is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = string.IsNullOrWhiteSpace(feedError)
                    ? "The LEO ACCESS release feed is not available."
                    : feedError
            });

        // Explicitly block serving > 1.1.6 updates to clients that report a broken < 1.1.7 updater.
        if (!string.IsNullOrWhiteSpace(clientVersion)
            && ReleaseVersionComparer.Compare(clientVersion.Trim(), MinimumSafeAutoUpdateClientVersion) < 0
            && ReleaseVersionComparer.Compare(manifest.Version, "1.1.6") > 0)
        {
            manifest = manifest with
            {
                Version = "1.1.6",
                ReleaseNotes = "Automatic updates require Controller 1.1.7 or newer. Please download the latest installer from /download/."
            };
        }

        var baseUri = ResolvePublicBaseUri();
        return Ok(manifest with
        {
            DownloadUrl = ResolveUrl(baseUri, manifest.DownloadUrl),
            InstallerDownloadUrl = string.IsNullOrWhiteSpace(manifest.InstallerDownloadUrl)
                ? null
                : ResolveUrl(baseUri, manifest.InstallerDownloadUrl)
        });
    }

    [AllowAnonymous]
    [HttpGet("api/downloads/controller/update-package")]
    public IActionResult DownloadUpdatePackage()
    {
        var path = Path.Combine(_environment.ContentRootPath, UpdateZipRelativePath);
        var clientVersion = Request.Headers["X-LeoAccess-Client-Version"].FirstOrDefault()
            ?? Request.Query["clientVersion"].FirstOrDefault();
        var canUseSafeChannel = !string.IsNullOrWhiteSpace(clientVersion)
            && ReleaseVersionComparer.Compare(clientVersion.Trim(), MinimumHeaderGatedClientVersion) >= 0;
        var manifestPath = Path.Combine(
            _environment.ContentRootPath,
            canUseSafeChannel ? SafeChannelReleaseRelativePath : ReleaseRelativePath);

        if (!_releaseIntegrity.TryLoadValidated(manifestPath, path, installerPackagePath: null, out _, out var error)
            && canUseSafeChannel)
        {
            manifestPath = Path.Combine(_environment.ContentRootPath, ReleaseRelativePath);
            _releaseIntegrity.TryLoadValidated(manifestPath, path, installerPackagePath: null, out _, out error);
        }

        if (!_releaseIntegrity.TryLoadValidated(manifestPath, path, installerPackagePath: null, out _, out error))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error });

        ApplyFeedHeaders();
        return PhysicalFile(path, "application/zip", "LEO-ACCESS-Update.zip", enableRangeProcessing: true);
    }

    [Authorize]
    [HttpGet("api/updates/host/latest")]
    [HttpHead("api/updates/host/latest")]
    public async Task<ActionResult<ReleaseManifestDto>> HostLatest(CancellationToken cancellationToken)
    {
        if (!IsDeviceOrAdminCaller())
            return Forbid();

        ApplyFeedHeaders();
        var snapshot = await _hostPackages.TryGetCurrentPackageAsync(cancellationToken);
        if (snapshot is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "No verified host agent update package is currently staged." });

        var baseUri = ResolvePublicBaseUri();
        return Ok(snapshot.Manifest with
        {
            DownloadUrl = ResolveUrl(baseUri, snapshot.Manifest.DownloadUrl)
        });
    }

    [Authorize]
    [HttpGet("api/updates/host/package")]
    public async Task<IActionResult> DownloadHostUpdatePackage(CancellationToken cancellationToken)
    {
        if (!IsDeviceOrAdminCaller())
            return Forbid();

        var snapshot = await _hostPackages.TryGetCurrentPackageAsync(cancellationToken);
        if (snapshot is null || !System.IO.File.Exists(snapshot.ZipPath))
            return NotFound(new { error = "The staged host agent update package is not available." });

        ApplyFeedHeaders();
        return PhysicalFile(snapshot.ZipPath, "application/zip", "LeoAccess.Host.Agent.zip", enableRangeProcessing: true);
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpPost("api/updates/host/notify")]
    public async Task<ActionResult<HostUpdateNotificationDto>> NotifyConnectedHostsOfUpdate(CancellationToken cancellationToken)
    {
        var snapshot = await _hostPackages.TryGetCurrentPackageAsync(cancellationToken);
        if (snapshot is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "No verified host agent update package is currently staged." });

        await _notifier.NotifyHostUpdateAvailableAsync(snapshot.Notification, cancellationToken);
        return Ok(snapshot.Notification);
    }

    private bool IsDeviceOrAdminCaller()
    {
        var participantType = User.FindFirst("participant_type")?.Value;
        return string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase)
            || User.IsInRole(AppRoles.Administrator);
    }

    private string ResolvePublicBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(_relayOptions.PublicBaseUrl)
            && Uri.TryCreate(_relayOptions.PublicBaseUrl.Trim(), UriKind.Absolute, out var configured))
        {
            return configured.ToString().TrimEnd('/');
        }

        return $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
    }

    private static string ResolveUrl(string baseUri, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return value;
        if (Uri.TryCreate(value, UriKind.Absolute, out var absolute)
            && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
        {
            return absolute.ToString();
        }
        return $"{baseUri.TrimEnd('/')}/{value.TrimStart('/')}";
    }

    private void ApplyFeedHeaders()
    {
        Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        Response.Headers.Pragma = "no-cache";
    }
}
