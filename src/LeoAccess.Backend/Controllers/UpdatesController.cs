using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using LeoAccess.Backend.Configuration;
using LeoAccess.Contracts.Updates;

namespace LeoAccess.Backend.Controllers;

/// <summary>
/// Single authoritative release feed shared by the website and the installed application updater.
/// Release metadata and the update ZIP are staged together by the release build.
/// </summary>
[ApiController]
public sealed class UpdatesController : ControllerBase
{
    private const string ReleaseRelativePath = "App_Data/Releases/latest.json";
    private const string UpdateZipRelativePath = "App_Data/Releases/ControllerUpdate.zip";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IWebHostEnvironment _environment;
    private readonly RelayOptions _relayOptions;

    public UpdatesController(IWebHostEnvironment environment, RelayOptions relayOptions)
    {
        _environment = environment;
        _relayOptions = relayOptions;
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
