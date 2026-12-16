using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using LeoAccess.Backend.Configuration;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Updates;

namespace LeoAccess.Backend.Controllers;

/// <summary>
/// Single authoritative release feed shared by the website and the installed application updater,
/// plus authenticated host-agent update endpoints for online and reconnecting hosts.
/// </summary>
[ApiController]
public sealed class UpdatesController : ControllerBase
{
    private const string ReleaseRelativePath = "App_Data/Releases/latest.json";
    private const string UpdateZipRelativePath = "App_Data/Releases/ControllerUpdate.zip";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IWebHostEnvironment _environment;
    private readonly RelayOptions _relayOptions;
    private readonly HostUpdatePackageService _hostPackages;
    private readonly ControlPlaneNotifier _notifier;

    public UpdatesController(
        IWebHostEnvironment environment,
        RelayOptions relayOptions,
        HostUpdatePackageService hostPackages,
        ControlPlaneNotifier notifier)
    {
        _environment = environment;
        _relayOptions = relayOptions;
        _hostPackages = hostPackages;
        _notifier = notifier;
    }

    [AllowAnonymous]
    [HttpGet("api/updates/latest")]
    [HttpHead("api/updates/latest")]
    public ActionResult<ReleaseManifestDto> Latest()
    {
        ApplyFeedHeaders();
        var manifest = LoadManifest();
        if (manifest is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The LEO ACCESS release feed is not available." });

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
        if (!System.IO.File.Exists(path))
            return NotFound(new { error = "The staged update package is not available." });

        ApplyFeedHeaders();
        return PhysicalFile(path, "application/zip", "LEO-ACCESS-Update.zip", enableRangeProcessing: true);
    }

    [Authorize]
    [HttpGet("api/updates/host/latest")]
    [HttpHead("api/updates/host/latest")]
    public ActionResult<ReleaseManifestDto> HostLatest()
    {
        if (!IsDeviceOrAdminCaller())
            return Forbid();

        ApplyFeedHeaders();
        var snapshot = _hostPackages.TryGetCurrentPackage();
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
    public IActionResult DownloadHostUpdatePackage()
    {
        if (!IsDeviceOrAdminCaller())
            return Forbid();

        var snapshot = _hostPackages.TryGetCurrentPackage();
        if (snapshot is null || !System.IO.File.Exists(snapshot.ZipPath))
            return NotFound(new { error = "The staged host agent update package is not available." });

        ApplyFeedHeaders();
        return PhysicalFile(snapshot.ZipPath, "application/zip", "LeoAccess.Host.Agent.zip", enableRangeProcessing: true);
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpPost("api/updates/host/notify")]
    public async Task<ActionResult<HostUpdateNotificationDto>> NotifyConnectedHostsOfUpdate(CancellationToken cancellationToken)
    {
        var snapshot = _hostPackages.TryGetCurrentPackage();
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

    private ReleaseManifestDto? LoadManifest()
    {
        var path = Path.Combine(_environment.ContentRootPath, ReleaseRelativePath);
        if (!System.IO.File.Exists(path))
            return null;

        try
        {
            return JsonSerializer.Deserialize<ReleaseManifestDto>(
                System.IO.File.ReadAllText(path),
                JsonOptions);
        }
        catch
        {
            return null;
        }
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
