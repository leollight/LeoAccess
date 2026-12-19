using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace LeoAccess.Backend.Controllers;

/// <summary>
/// Safe notification landing pages. Windows browsers are offered the installed LEO ACCESS
/// deep link and fall back to the public website; every other device goes straight to the
/// website landing page. No authentication or session tokens are ever placed in these URLs.
/// </summary>
[ApiController]
public sealed class OpenLinksController : ControllerBase
{
    private static readonly HashSet<string> AllowedTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        "account", "wallet", "connections", "hosts", "support", "profile"
    };

    [AllowAnonymous]
    [EnableRateLimiting("AuthEndpoints")]
    [HttpGet("/open/account")]
    public IActionResult OpenAccount([FromQuery] string? target)
    {
        Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        Response.Headers.Pragma = "no-cache";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.XFrameOptions = "DENY";
        Response.Headers["Referrer-Policy"] = "no-referrer";

        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        Response.Headers.ContentSecurityPolicy =
            $"default-src 'none'; object-src 'none'; style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

        var normalizedTarget = AllowedTargets.Contains(target ?? string.Empty)
            ? target!.Trim().ToLowerInvariant()
            : "account";
        var userAgent = Request.Headers.UserAgent.ToString();
        var isWindows = userAgent.Contains("Windows", StringComparison.OrdinalIgnoreCase);

        if (!isWindows)
            return Redirect("/");

        var deepLink = $"leoaccess://open?target={WebUtility.UrlEncode(normalizedTarget)}";
        var encodedDeepLink = WebUtility.HtmlEncode(deepLink);
        var html = new StringBuilder()
            .AppendLine("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"/>")
            .AppendLine("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"/>")
            .AppendLine("<title>Opening LEO ACCESS</title>")
            .Append("<style nonce=\"").Append(WebUtility.HtmlEncode(nonce)).AppendLine("\">")
            .AppendLine("body{margin:0;min-height:100vh;display:grid;place-items:center;background:#061b49;color:#eef8ff;font-family:'Segoe UI',system-ui,sans-serif;text-align:center}")
            .AppendLine(".card{max-width:520px;padding:36px;border:1px solid rgba(112,190,255,.2);border-radius:20px;background:#071b3d;box-shadow:0 24px 80px rgba(0,0,0,.35)}")
            .AppendLine("h1{margin:0 0 10px;font-size:22px}p{margin:0 0 18px;color:#9fc0e2;line-height:1.6}a{color:#4de6ff}")
            .AppendLine("</style></head><body><main class=\"card\">")
            .AppendLine("<h1>Opening LEO ACCESS</h1>")
            .AppendLine("<p>If the installed application does not open automatically, use the button below.</p>")
            .Append("<p><a id=\"open\" href=\"").Append(encodedDeepLink).AppendLine("\">Open LEO ACCESS</a></p>")
            .AppendLine("<p><a href=\"/\">Continue to the LEO ACCESS website</a></p>")
            .Append("</main><script nonce=\"").Append(WebUtility.HtmlEncode(nonce)).AppendLine("\">")
            .Append("const deep='").Append(deepLink.Replace("\\", "\\\\").Replace("'", "\\'")).AppendLine("';")
            .AppendLine("let navigated=false;")
            .AppendLine("window.location.href=deep;")
            .AppendLine("setTimeout(function(){if(!document.hidden){window.location.replace('/');}},2200);")
            .AppendLine("</script></body></html>")
            .ToString();

        return Content(html, "text/html; charset=utf-8", Encoding.UTF8);
    }
}
