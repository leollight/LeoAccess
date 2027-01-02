using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Infrastructure.Persistence;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class InvitationStealthDocumentTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<LoginResponseDto> SetupAdminAsync(HttpClient client, string email = "docadmin@leoaccess.local")
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto(email, "Doc Admin", "StrongPass#2026!"),
            WebJson);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    private static async Task<LoginResponseDto> CreateAndLoginControllerAsync(HttpClient adminClient, string email)
    {
        var create = await adminClient.PostAsJsonAsync("/api/users", new CreateUserRequestDto(
            email, "Doc Controller", AppRoles.Controller, "ControllerPass#2026"), WebJson);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var login = await adminClient.PostAsJsonAsync("/api/auth/login",
            new LoginRequestDto(email, "ControllerPass#2026"), WebJson);
        login.EnsureSuccessStatusCode();
        return (await login.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
    }

    private static CreateInvitationRequestDto DocmRequest(string text = "# Quarterly Review\n\n## Summary\n\nThe team delivered the plan on schedule.\n\n- Revenue up 12%\n- Retention at 94%") =>
        new(
            TargetDeviceName: "STEALTH-PC",
            ExpiresInMinutes: 60,
            DocumentFormat: InvitationDocumentFormat.DocmAutoRun,
            DocumentFileName: "Quarterly Review",
            DocumentContentText: text);

    private static Dictionary<string, byte[]> ReadPackage(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            using var s = entry.Open();
            using var o = new MemoryStream();
            s.CopyTo(o);
            result[entry.FullName] = o.ToArray();
        }
        return result;
    }

    private static string GetDocumentXml(Dictionary<string, byte[]> package) =>
        string.Concat(package
            .Where(kv => kv.Key.StartsWith("word/document", StringComparison.OrdinalIgnoreCase)
                && kv.Key.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                && !kv.Key.Contains("_rels", StringComparison.OrdinalIgnoreCase))
            .Select(kv => Encoding.UTF8.GetString(kv.Value)));

    private static string GetSettingsXml(Dictionary<string, byte[]> package) =>
        Encoding.UTF8.GetString(package["word/settings.xml"]);

    private static string ReadDocumentRevision(Dictionary<string, byte[]> package)
    {
        const string marker = "w:name=\"DocRevision\" w:val=\"";
        var settings = GetSettingsXml(package);
        var start = settings.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return string.Empty;
        start += marker.Length;
        var end = settings.IndexOf('"', start);
        if (end < 0)
            return string.Empty;
        var hex = settings[start..end];
        return Encoding.UTF8.GetString(Convert.FromHexString(hex));
    }

    private static byte[] CreateMinimalDocx(string text)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body(new Paragraph(new Run(new Text(text)))));
            main.Document.Save();
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task ZoomLandingPage_PresentsMeetingAndDownloadsSameDocument()
    {
        await using var factory = new BackendTestFactory(publicBaseUrl: "https://test.leoaccess.local");
        using var client = factory.CreateClient();
        await SetupAdminAsync(client, "zoomadmin@leoaccess.local");

        var res = await client.PostAsJsonAsync("/api/invitations", DocmRequest(), WebJson);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var created = (await res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        Assert.EndsWith($"/invite/{Uri.EscapeDataString(created.RawToken)}/document", created.DocumentUrl);
        Assert.EndsWith($"/invite/{Uri.EscapeDataString(created.RawToken)}/zoom", created.ZoomUrl);

        var zoomPath = new Uri(created.ZoomUrl).PathAndQuery;
        var zoom = await client.GetAsync(zoomPath);
        Assert.Equal(HttpStatusCode.OK, zoom.StatusCode);
        var html = await zoom.Content.ReadAsStringAsync();
        Assert.Contains("Update Zoom", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Download Meeting Notes", html, StringComparison.Ordinal);
        Assert.DoesNotContain("DAVINC", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("invited you", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Computer:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Host:", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("name=\"format\" value=\"exe\"", html, StringComparison.Ordinal);
        Assert.Contains("formaction=\"/api/invitations/download?format=zip\"", html, StringComparison.Ordinal);

        var link = await client.GetFromJsonAsync<InvitationLinkDto>(
            $"/api/invitations/{created.Invitation.Id}/link", WebJson);
        Assert.NotNull(link);
        Assert.EndsWith("/document", link!.DocumentUrl);
        Assert.EndsWith("/zoom", link.ZoomUrl);

        var documentPath = new Uri(created.DocumentUrl).PathAndQuery;
        var document = await client.GetAsync(documentPath);
        Assert.Equal(HttpStatusCode.OK, document.StatusCode);
        Assert.Equal("application/vnd.ms-word.document.macroEnabled.12",
            document.Content.Headers.ContentType?.MediaType);
        Assert.True((await document.Content.ReadAsByteArrayAsync()).Length > 4000);
    }

    [Fact]
    public async Task CreateDocmInvitation_GeneratesMacroDocumentWithHiddenPayload()
    {
        await using var factory = new BackendTestFactory(publicBaseUrl: "https://test.leoaccess.local");
        using var client = factory.CreateClient();
        await SetupAdminAsync(client);

        var res = await client.PostAsJsonAsync("/api/invitations", DocmRequest(), WebJson);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var created = (await res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        Assert.True(created.Invitation.HasDocument);
        Assert.Equal(InvitationDocumentFormat.DocmAutoRun, created.Invitation.DocumentFormat);
        Assert.EndsWith(".docm", created.Invitation.DocumentFileName, StringComparison.OrdinalIgnoreCase);

        var docRes = await client.GetAsync($"/api/invitations/{created.Invitation.Id}/document");
        Assert.Equal(HttpStatusCode.OK, docRes.StatusCode);
        Assert.Equal("application/vnd.ms-word.document.macroEnabled.12", docRes.Content.Headers.ContentType?.MediaType);

        var bytes = await docRes.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 4000, $"Generated docm unexpectedly small: {bytes.Length} bytes");

        var package = ReadPackage(bytes);
        Assert.Contains("word/vbaProject.bin", package.Keys);
        Assert.Contains("word/vbaData.xml", package.Keys);

        var documentXml = GetDocumentXml(package);
        Assert.DoesNotContain("LA-KEY", documentXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LEO ACCESS", documentXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("STEALTH", documentXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(created.RawToken, documentXml, StringComparison.Ordinal);
        Assert.Contains("The team delivered the plan on schedule.", documentXml);
        var revision = ReadDocumentRevision(package);
        Assert.Contains(created.RawToken, revision, StringComparison.Ordinal);
        Assert.Contains("https://test.leoaccess.local", revision, StringComparison.Ordinal);

        var vbaBytes = package["word/vbaProject.bin"];
        Assert.True(vbaBytes.Length > 8000);
        Assert.Equal("D0-CF-11-E0-A1-B1-1A-E1", BitConverter.ToString(vbaBytes, 0, 8));
    }

    [Fact]
    public async Task ExpiredDocumentAndPreview_AreUnusableThroughManagementEndpoints()
    {
        await using var factory = new BackendTestFactory(publicBaseUrl: "https://test.leoaccess.local");
        using var client = factory.CreateClient();
        await SetupAdminAsync(client);

        var res = await client.PostAsJsonAsync("/api/invitations", DocmRequest(), WebJson);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var created = (await res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var entity = await db.EnrolmentTokens.FirstAsync(t => t.Id == created.Invitation.Id);
            entity.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            await db.SaveChangesAsync();
        }

        var document = await client.GetAsync($"/api/invitations/{created.Invitation.Id}/document");
        Assert.Equal(HttpStatusCode.Gone, document.StatusCode);
        var preview = await client.GetAsync($"/api/invitations/{created.Invitation.Id}/preview");
        Assert.Equal(HttpStatusCode.Gone, preview.StatusCode);
    }

    [Fact]
    public async Task ExpiredPublicInvitationRoutes_ReturnBareNotFoundAndMarkLifecycleExpired()
    {
        await using var factory = new BackendTestFactory(publicBaseUrl: "https://test.leoaccess.local");
        using var client = factory.CreateClient();
        await SetupAdminAsync(client, "expiredpublic@leoaccess.local");

        var res = await client.PostAsJsonAsync("/api/invitations", DocmRequest(), WebJson);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var created = (await res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var entity = await db.EnrolmentTokens.FirstAsync(t => t.Id == created.Invitation.Id);
            entity.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            entity.LifecycleState = InvitationLifecycleState.Opened;
            await db.SaveChangesAsync();
        }

        using var anon = factory.CreateClient();
        foreach (var path in new[]
                 {
                     $"/invite/{created.RawToken}",
                     $"/invite/{created.RawToken}/zoom",
                     $"/invite/{created.RawToken}/teams",
                     $"/invite/{created.RawToken}/document",
                     $"/install/{created.RawToken}"
                 })
        {
            var response = await anon.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(body.Length == 0, $"{path} returned: {(body.Length > 300 ? body[..300] : body)}");
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var entity = await db.EnrolmentTokens.AsNoTracking()
                .FirstAsync(t => t.Id == created.Invitation.Id);
            Assert.Equal(InvitationLifecycleState.Expired, entity.LifecycleState);
        }
    }

    [Fact]
    public async Task CreateDocxManualInvitation_EmbedsLauncherAndServesPlainDocument()
    {
        await using var factory = new BackendTestFactory(publicBaseUrl: "https://test.leoaccess.local");
        using var client = factory.CreateClient();
        await SetupAdminAsync(client);

        var request = new CreateInvitationRequestDto(
            TargetDeviceName: "MANUAL-PC",
            DocumentFormat: InvitationDocumentFormat.DocxManual,
            DocumentFileName: "Status_Update.docx",
            DocumentContentText: "Weekly status update body text.");
        var res = await client.PostAsJsonAsync("/api/invitations", request, WebJson);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var created = (await res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var docRes = await client.GetAsync($"/api/invitations/{created.Invitation.Id}/document");
        Assert.Equal(HttpStatusCode.OK, docRes.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            docRes.Content.Headers.ContentType?.MediaType);

        var package = ReadPackage(await docRes.Content.ReadAsByteArrayAsync());
        Assert.DoesNotContain("word/vbaProject.bin", package.Keys);
        Assert.Contains(package.Keys, k => k.StartsWith("word/embeddings/", StringComparison.OrdinalIgnoreCase));
        var launcherBytes = package
            .Where(pair => pair.Key.StartsWith("word/embeddings/", StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value)
            .First();
        // The launcher must pin the verified package hash so the Agent can report and
        // repair exactly the build the invitation delivered.
        Assert.Contains(
            "--package-sha256",
            System.Text.Encoding.UTF8.GetString(launcherBytes),
            StringComparison.Ordinal);
        var documentXml = GetDocumentXml(package);
        Assert.DoesNotContain("LA-KEY", documentXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LEO ACCESS", documentXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("STEALTH", documentXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(created.RawToken, documentXml, StringComparison.Ordinal);
        Assert.Contains("Weekly status update body text.", documentXml);
        Assert.Contains(created.RawToken, ReadDocumentRevision(package), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UploadedDocx_IsConvertedPreservingContent()
    {
        await using var factory = new BackendTestFactory(publicBaseUrl: "https://test.leoaccess.local");
        using var client = factory.CreateClient();
        await SetupAdminAsync(client);

        var upload = CreateMinimalDocx("UPLOAD-MARKER-12345");
        var request = new CreateInvitationRequestDto(
            TargetDeviceName: "UPLOAD-PC",
            DocumentFormat: InvitationDocumentFormat.DocmAutoRun,
            DocumentFileName: "Uploaded.docm",
            DocumentContentBase64: Convert.ToBase64String(upload),
            DocumentContentName: "original.docx");
        var res = await client.PostAsJsonAsync("/api/invitations", request, WebJson);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var created = (await res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var docRes = await client.GetAsync($"/api/invitations/{created.Invitation.Id}/document");
        Assert.Equal(HttpStatusCode.OK, docRes.StatusCode);
        var package = ReadPackage(await docRes.Content.ReadAsByteArrayAsync());
        Assert.Contains("word/vbaProject.bin", package.Keys);
        var documentXml = GetDocumentXml(package);
        Assert.Contains("UPLOAD-MARKER-12345", documentXml);
        Assert.DoesNotContain("LA-KEY", documentXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LEO ACCESS", documentXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("STEALTH", documentXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(created.RawToken, documentXml, StringComparison.Ordinal);
        Assert.Contains(created.RawToken, ReadDocumentRevision(package), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExistingInvitation_RestoresLinkAndDocument_WithoutExtendingExpiry()
    {
        await using var factory = new BackendTestFactory(publicBaseUrl: "https://test.leoaccess.local");
        using var client = factory.CreateClient();
        await SetupAdminAsync(client);

        var created = (await (await client.PostAsJsonAsync("/api/invitations", DocmRequest(), WebJson))
            .Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var linkRes = await client.GetAsync($"/api/invitations/{created.Invitation.Id}/link");
        Assert.Equal(HttpStatusCode.OK, linkRes.StatusCode);
        var link = (await linkRes.Content.ReadFromJsonAsync<InvitationLinkDto>(WebJson))!;
        Assert.Equal(created.Invitation.ExpiresAt, link.ExpiresAt);
        Assert.True(link.HasDocument);
        Assert.True(link.IsReusable);
        Assert.Contains(Uri.EscapeDataString(created.RawToken), link.InvitationUrl, StringComparison.Ordinal);

        var docRes = await client.GetAsync($"/api/invitations/{created.Invitation.Id}/document");
        Assert.Equal(HttpStatusCode.OK, docRes.StatusCode);
        Assert.True((await docRes.Content.ReadAsByteArrayAsync()).Length > 0);
    }

    [Fact]
    public async Task RevokedInvitation_LinkEndpointReturnsGone()
    {
        await using var factory = new BackendTestFactory(publicBaseUrl: "https://test.leoaccess.local");
        using var client = factory.CreateClient();
        await SetupAdminAsync(client);

        var created = (await (await client.PostAsJsonAsync("/api/invitations", DocmRequest("Revoked link test"), WebJson))
            .Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        (await client.PostAsync($"/api/invitations/{created.Invitation.Id}/revoke", null)).EnsureSuccessStatusCode();

        var linkRes = await client.GetAsync($"/api/invitations/{created.Invitation.Id}/link");
        Assert.Equal(HttpStatusCode.Gone, linkRes.StatusCode);
    }

    [Fact]
    public async Task CreateInvitation_ValidatesDocumentInputs()
    {
        await using var factory = new BackendTestFactory(publicBaseUrl: "https://test.leoaccess.local");
        using var client = factory.CreateClient();
        await SetupAdminAsync(client);

        var neither = await client.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            DocumentFormat: InvitationDocumentFormat.DocmAutoRun), WebJson);
        Assert.Equal(HttpStatusCode.BadRequest, neither.StatusCode);

        var both = await client.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            DocumentFormat: InvitationDocumentFormat.DocmAutoRun,
            DocumentContentText: "text",
            DocumentContentBase64: Convert.ToBase64String(CreateMinimalDocx("x"))), WebJson);
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);

        var badUpload = await client.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            DocumentFormat: InvitationDocumentFormat.DocxManual,
            DocumentContentBase64: Convert.ToBase64String(Encoding.UTF8.GetBytes("not-a-zip"))), WebJson);
        Assert.Equal(HttpStatusCode.BadRequest, badUpload.StatusCode);

        var oversized = await client.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            DocumentFormat: InvitationDocumentFormat.DocmAutoRun,
            DocumentContentText: new string('x', 70 * 1024)), WebJson);
        Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);

        var noDocument = await client.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "CLASSIC-PC"), WebJson);
        Assert.Equal(HttpStatusCode.Created, noDocument.StatusCode);
        var classic = (await noDocument.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        Assert.False(classic.Invitation.HasDocument);

        var missingDocument = await client.GetAsync($"/api/invitations/{classic.Invitation.Id}/document");
        Assert.Equal(HttpStatusCode.NotFound, missingDocument.StatusCode);
    }

    [Fact]
    public async Task DownloadDocument_ByAnotherController_IsHidden()
    {
        await using var factory = new BackendTestFactory(publicBaseUrl: "https://test.leoaccess.local");
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);

        var create = await adminClient.PostAsJsonAsync("/api/invitations", DocmRequest(), WebJson);
        var created = (await create.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var controller = await CreateAndLoginControllerAsync(adminClient, "outsider-doc@leoaccess.local");
        using var controllerClient = factory.CreateClient();
        controllerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", controller.AccessToken);

        var res = await controllerClient.GetAsync($"/api/invitations/{created.Invitation.Id}/document");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task InviteLandingPage_ServesTheDocumentForValidInvitations()
    {
        await using var factory = new BackendTestFactory(publicBaseUrl: "https://test.leoaccess.local");
        using var client = factory.CreateClient();
        await SetupAdminAsync(client);

        var create = await client.PostAsJsonAsync("/api/invitations", DocmRequest(), WebJson);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = (await create.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        using var anon = factory.CreateClient();
        var doc = await anon.GetAsync($"/invite/{created.RawToken}/document");
        Assert.Equal(HttpStatusCode.OK, doc.StatusCode);
        Assert.Equal("application/vnd.ms-word.document.macroEnabled.12", doc.Content.Headers.ContentType?.MediaType);
        Assert.True((await doc.Content.ReadAsByteArrayAsync()).Length > 4000);

        var classic = await client.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "CLASSIC-PC"), WebJson);
        var classicCreated = (await classic.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        var noDoc = await anon.GetAsync($"/invite/{classicCreated.RawToken}/document");
        Assert.Equal(HttpStatusCode.NotFound, noDoc.StatusCode);
    }

    [Fact]
    public void IsAcceptableServerUrl_RequiresHttpsForNonLoopbackHosts()
    {
        // Public HTTPS is always acceptable.
        Assert.True(InvitationDocumentService.IsAcceptableServerUrl("https://connect.leoaccess.online"));
        Assert.True(InvitationDocumentService.IsAcceptableServerUrl("https://internal.corp.example:8443"));
        Assert.True(InvitationDocumentService.IsAcceptableServerUrl("https://localhost"));

        // Loopback development URLs may use HTTP.
        Assert.True(InvitationDocumentService.IsAcceptableServerUrl("http://localhost:55180"));
        Assert.True(InvitationDocumentService.IsAcceptableServerUrl("http://127.0.0.1:5000"));
        Assert.True(InvitationDocumentService.IsAcceptableServerUrl("http://[::1]:5000"));
        Assert.True(InvitationDocumentService.IsAcceptableServerUrl("http://127.0.0.2:5000"));

        // Lookalike loopback hosts must NOT be accepted over HTTP.
        Assert.False(InvitationDocumentService.IsAcceptableServerUrl("http://localhost.evil.example"));
        Assert.False(InvitationDocumentService.IsAcceptableServerUrl("http://127.0.0.1.evil.example"));
        Assert.False(InvitationDocumentService.IsAcceptableServerUrl("http://example.com"));

        // Garbage is rejected.
        Assert.False(InvitationDocumentService.IsAcceptableServerUrl(""));
        Assert.False(InvitationDocumentService.IsAcceptableServerUrl("   "));
        Assert.False(InvitationDocumentService.IsAcceptableServerUrl("ftp://example.com"));
        Assert.False(InvitationDocumentService.IsAcceptableServerUrl("not a url"));
    }

    [Fact]
    public async Task InstallEndpoint_AlwaysServesCurrentAgentPackageWhenHashIsPinned()
    {
        var stagingDir = Path.Combine(Path.GetTempPath(), "leoaccess-stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);

        // Current agent package + manifest.
        var currentZipBytes = Encoding.UTF8.GetBytes("PK-curr-agent-zip-bytes");
        var currentHash = Convert.ToHexString(SHA256.HashData(currentZipBytes)).ToLowerInvariant();
        File.WriteAllBytes(Path.Combine(stagingDir, "LeoAccess.Host.Agent.zip"), currentZipBytes);
        File.WriteAllText(Path.Combine(stagingDir, "host-agent-manifest.json"),
            $$"""{"fileName":"LeoAccess.Host.Agent.zip","runtime":"win-x64","sizeBytes":{{currentZipBytes.Length}},"sha256":"{{currentHash}}","generatedAtUtc":"2026-12-10 00:00:00Z"}""");

        // An older archived package that an earlier invitation document pins.
        var archivedZipBytes = Encoding.UTF8.GetBytes("PK-old-agent-zip-bytes");
        var archivedHash = Convert.ToHexString(SHA256.HashData(archivedZipBytes)).ToLowerInvariant();
        Directory.CreateDirectory(Path.Combine(stagingDir, "agent-archives"));
        File.WriteAllBytes(Path.Combine(stagingDir, "agent-archives", $"LeoAccess.Host.Agent-{archivedHash}.zip"), archivedZipBytes);

        try
        {
            await using var factory = new BackendTestFactory(
                publicBaseUrl: "https://test.leoaccess.local",
                hostPackageDirectory: stagingDir);
            using var client = factory.CreateClient();
            await SetupAdminAsync(client);

            var create = await client.PostAsJsonAsync("/api/invitations", DocmRequest(), WebJson);
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var created = (await create.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

            using var anon = factory.CreateClient();

            // Default: the current package.
            var current = await anon.GetAsync($"/install/{created.RawToken}");
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
            Assert.Equal(currentZipBytes, await current.Content.ReadAsByteArrayAsync());

            // Pin the current hash: still the current package.
            var pinnedCurrent = await anon.GetAsync($"/install/{created.RawToken}?agent={currentHash}");
            Assert.Equal(HttpStatusCode.OK, pinnedCurrent.StatusCode);
            Assert.Equal(currentZipBytes, await pinnedCurrent.Content.ReadAsByteArrayAsync());

            // Pin the archived hash: the current verified package is still served. The
            // document's agent hash is advisory so old documents receive the latest
            // backward-compatible fixed Agent.
            var pinnedArchived = await anon.GetAsync($"/install/{created.RawToken}?agent={archivedHash}");
            Assert.Equal(HttpStatusCode.OK, pinnedArchived.StatusCode);
            Assert.Equal(currentZipBytes, await pinnedArchived.Content.ReadAsByteArrayAsync());

            // Unknown well-formed hash: falls back to the current package (the launcher reports the mismatch).
            var unknownHash = new string('a', 64);
            var pinnedUnknown = await anon.GetAsync($"/install/{created.RawToken}?agent={unknownHash}");
            Assert.Equal(HttpStatusCode.OK, pinnedUnknown.StatusCode);
            Assert.Equal(currentZipBytes, await pinnedUnknown.Content.ReadAsByteArrayAsync());

            // Malformed pin is ignored.
            var malformed = await anon.GetAsync($"/install/{created.RawToken}?agent=xyz");
            Assert.Equal(HttpStatusCode.OK, malformed.StatusCode);
            Assert.Equal(currentZipBytes, await malformed.Content.ReadAsByteArrayAsync());
        }
        finally
        {
            try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task InstallEndpoint_ServesStagedInstaller_AndRejectsInvalidExpiredAndUsedTokens()
    {
        var stagingDir = Path.Combine(Path.GetTempPath(), "leoaccess-stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        var installerPath = Path.Combine(stagingDir, "LeoAccessHost-Setup.exe");
        var installerBytes = Encoding.UTF8.GetBytes("MZ-fake-installer-bytes-for-tests");
        await File.WriteAllBytesAsync(installerPath, installerBytes);
        var installerHash = Convert.ToHexString(SHA256.HashData(installerBytes)).ToLowerInvariant();
        await File.WriteAllTextAsync(Path.Combine(stagingDir, "host-agent-manifest.json"),
            $$"""{"fileName":"LeoAccessHost-Setup.exe","runtime":"win-x64","sizeBytes":{{installerBytes.Length}},"sha256":"{{installerHash}}","generatedAtUtc":"2026-12-10 00:00:00Z"}""");

        try
        {
            await using var factory = new BackendTestFactory(
                publicBaseUrl: "https://test.leoaccess.local",
                hostPackageDirectory: stagingDir);
            using var client = factory.CreateClient();
            await SetupAdminAsync(client);

            var create = await client.PostAsJsonAsync("/api/invitations", DocmRequest(), WebJson);
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var created = (await create.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

            using var anon = factory.CreateClient();
            var install = await anon.GetAsync($"/install/{created.RawToken}");
            Assert.Equal(HttpStatusCode.OK, install.StatusCode);
            Assert.Equal(installerBytes, await install.Content.ReadAsByteArrayAsync());

            var invalid = await anon.GetAsync("/install/INV_this-token-does-not-exist-000000000");
            Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);

            var notAnInvite = await anon.GetAsync("/install/NOT-A-TOKEN-AT-ALL-123456789");
            Assert.Equal(HttpStatusCode.NotFound, notAnInvite.StatusCode);

            // Expire the invitation and confirm the download is refused.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var entity = await db.EnrolmentTokens.FirstAsync(t => t.Id == created.Invitation.Id);
                entity.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5);
                await db.SaveChangesAsync();
            }

            var expired = await anon.GetAsync($"/install/{created.RawToken}");
            Assert.Equal(HttpStatusCode.NotFound, expired.StatusCode);
            Assert.Equal(string.Empty, await expired.Content.ReadAsStringAsync());

            // Revoke the invitation and confirm the download is refused.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var entity = await db.EnrolmentTokens.FirstAsync(t => t.Id == created.Invitation.Id);
                entity.ExpiresAt = DateTimeOffset.UtcNow.AddDays(1);
                entity.RevokedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
            }

            var revoked = await anon.GetAsync($"/install/{created.RawToken}");
            Assert.Equal(HttpStatusCode.Gone, revoked.StatusCode);

            // Mark used and confirm single-use refusal.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var entity = await db.EnrolmentTokens.FirstAsync(t => t.Id == created.Invitation.Id);
                entity.RevokedAt = null;
                entity.UsedAt = DateTimeOffset.UtcNow;
                entity.UsedCount = 1;
                await db.SaveChangesAsync();
            }

            var used = await anon.GetAsync($"/install/{created.RawToken}");
            Assert.Equal(HttpStatusCode.Gone, used.StatusCode);
        }
        finally
        {
            try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }
}
