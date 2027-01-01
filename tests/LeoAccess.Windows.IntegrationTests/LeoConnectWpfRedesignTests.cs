using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Threading;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Controller;
using LeoAccess.Controller.Dialogs;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class LeoAccessWpfRedesignTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed class NoopClipboard : IClipboardService
    {
        public List<string> History { get; } = new();
        public void SetText(string text) => History.Add(text);
    }

    private sealed class AlwaysConfirm : IConfirmationService
    {
        public bool Confirm(string title, string message, bool isDestructive = false) => true;
    }

    private sealed class StubStepUp : IStepUpAuthPrompt
    {
        public Task<StepUpPromptResult> PromptAsync(string actionTitle, string actionDetail, bool mfaEnabled) =>
            Task.FromResult(new StepUpPromptResult(true, "LeoWpfAdmin#2026!"));
    }

    [Fact]
    [Trait("Category", "LeoAccess")]
    public async Task LeoAccessWpf_HidesWorkspaceBeforeSignIn_EnforcesRoleSeparation_AndExposesProfile()
    {
        const string adminEmail = "wpf-leo-admin@example.com";
        const string adminPass = "LeoWpfAdmin#2026!";
        const string ctrlEmail = "wpf-leo-ctrl@example.com";
        const string ctrlPass = "LeoWpfCtrl#2026!";

        await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: true);
        await backend.StartAsync();

        using (var http = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) })
        {
            var setupRes = await http.PostAsJsonAsync(
                "/api/auth/setup",
                new AdminSetupRequestDto(adminEmail, "Leo Admin", adminPass),
                WebJson);
            setupRes.EnsureSuccessStatusCode();
            var adminLogin = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminLogin.AccessToken);

            var createCtrl = await http.PostAsJsonAsync(
                "/api/users",
                new CreateUserRequestDto(ctrlEmail, "Leo Controller", AppRoles.Controller, ctrlPass),
                WebJson);
            createCtrl.EnsureSuccessStatusCode();
        }

        var cfgStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var cfgDir);
        try
        {
            await RunOnStaAsync(async () =>
            {
                var client = new SessionClient(cfgStore);
                var win = new MainWindow(client, cfgStore, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp());
                try
                {
                    // 1. Before authentication: dedicated Leo Access auth shell visible, dashboard shell hidden, legacy status removed
                    Assert.Equal("LEO ACCESS", win.Title);
                    Assert.Equal(Visibility.Visible, win.AuthShellGrid.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.AuthenticatedShellGrid.Visibility);
                    Assert.Equal(Visibility.Visible, win.AuthBrandWhitePanel.Visibility);
                    Assert.Equal(198, win.AuthLogoEmblemImage.Width);
                    Assert.Equal(Visibility.Collapsed, win.ActivityFooterBorder.Visibility);
                    Assert.DoesNotContain("Ready. Configure backend URL", win.ActivityStatusText.Text, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(Visibility.Collapsed, win.BackendUrlBox.Visibility);
                    Assert.NotNull(win.ServerUrlSettingsBox);
                    Assert.NotNull(win.HeaderThemeToggleButton);
                    Assert.NotNull(win.NavSignOutButton);

                    // 2. Controller cannot sign into Administrator portal
                    await win.SignInProgrammaticallyAsync(backend.BaseUrl, ctrlEmail, ctrlPass, expectedRole: AppRoles.Administrator);
                    Assert.False(client.IsSignedIn);
                    Assert.Equal(Visibility.Visible, win.AuthShellGrid.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.AuthenticatedShellGrid.Visibility);

                    // 3. Controller signs into Controller portal -> Controller workspace shown, Admin nav hidden
                    await win.SignInProgrammaticallyAsync(backend.BaseUrl, ctrlEmail, ctrlPass, expectedRole: AppRoles.Controller);
                    Assert.True(client.IsSignedIn);
                    Assert.Equal(Visibility.Collapsed, win.AuthShellGrid.Visibility);
                    Assert.Equal(Visibility.Visible, win.AuthenticatedShellGrid.Visibility);
                    Assert.Equal("LEO ACCESS", win.Title);
                    Assert.Equal(Visibility.Collapsed, win.NavUsersButton.Visibility);
                    Assert.Null(win.FindName("NavAuditButton"));
                    Assert.Null(win.FindName("NavNetworkButton"));
                    Assert.Equal(Visibility.Collapsed, win.EmailConfigurationCard.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.ServerNetworkCard.Visibility);

                    // Ordinary users see Hosts with a read-only permission editor; the standalone
                    // Access Permissions page has been retired.
                    win.NavigateToSection(AdminNavSection.Devices);
                    Assert.Equal(Visibility.Visible, win.DevicesView.Visibility);
                    Assert.Null(win.FindName("PermissionsView"));
                    Assert.NotNull(win.HostPermissionEditor);
                    Assert.False(win.HostPermissionEditor.HasTarget);
                    Assert.NotNull(win.HostFilesGalleryButton);
                    Assert.NotNull(win.HostFilesKeylogsButton);
                    Assert.Null(win.FindName("AdminServerCheckCard"));
                    Assert.NotNull(win.AdminDiagnosticsCard);

                    // 4. Sidebar audit: "My Profile" is the 2nd menu item, and internal technical / account footer text is absent
                    var navButtons = win.SidebarNavStack.Children.OfType<System.Windows.Controls.Button>().ToList();
                    Assert.True(navButtons.Count >= 2);
                    Assert.Same(win.NavOverviewButton, navButtons[0]);
                    Assert.Same(win.NavLeoAccessButton, navButtons[1]);
                    Assert.Null(win.FindName("NavProfileButton"));
                    Assert.Null(win.FindName("SignedInUserRoleText"));
                    Assert.Null(win.FindName("MediaStatusText"));

                    // 5. User Profile is reached through Settings and displays account details
                    win.NavigateToSection(AdminNavSection.Profile);
                    Assert.Equal(Visibility.Visible, win.ProfileView.Visibility);
                    Assert.Equal("Profile", win.ProfilePageHeadingText.Text);
                    Assert.Equal(AccountIdentity.DisplayEmail(ctrlEmail), win.ProfileSummaryEmailText.Text);
                    var updated = await client.UpdateProfileAsync("Updated Controller Name", "upd-ctrl");
                    Assert.Equal("upd-ctrl", updated.Username);

                    // 6. Universal Host architecture: Host Identity Designer removed; Email 2FA & Host Credits available in Profile
                    Assert.Null(win.FindName("HostDesignerView"));
                    Assert.Null(win.FindName("NavHostDesignerButton"));
                    Assert.NotNull(win.FindName("RememberMeCheckBox"));
                    Assert.Null(win.FindName("ToggleEmailTwoFactorButton"));
                    Assert.Null(win.FindName("RedeemCreditCodeBox"));
                    Assert.NotNull(win.FindName("FundWalletButton"));
                    Assert.Equal(Visibility.Collapsed, win.ServerSettingsTile.Visibility);

                    // 7. Sign out hides dashboard immediately & restores Leo Access Auth screen
                    await win.SignOutProgrammaticallyAsync();
                    Assert.False(client.IsSignedIn);
                    Assert.Equal(Visibility.Visible, win.AuthShellGrid.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.AuthenticatedShellGrid.Visibility);

                    // 8. Administrator signs into Administrator portal -> Administrator Console shown (incl. People & Accounts + Server Migration)
                    await win.SignInProgrammaticallyAsync(backend.BaseUrl, adminEmail, adminPass, expectedRole: AppRoles.Administrator);
                    Assert.True(client.IsSignedIn);
                    Assert.Equal("LEO ACCESS", win.Title);
                    Assert.Equal(Visibility.Visible, win.NavUsersButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.NavHelpButton.Visibility);
                    Assert.Null(win.FindName("NavAuditButton"));
                    Assert.Null(win.FindName("NavNetworkButton"));
                    Assert.Equal(Visibility.Visible, win.EmailConfigurationCard.Visibility);
                    Assert.Equal(Visibility.Visible, win.ServerNetworkCard.Visibility);
                    win.NavigateToSection(AdminNavSection.EmailConfiguration);
                    Assert.Equal(Visibility.Visible, win.EmailConfigurationView.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.SettingsView.Visibility);
                    win.NavigateToSection(AdminNavSection.Settings);
                    Assert.Equal(Visibility.Visible, win.ServerSettingsTile.Visibility);

                    // Stage 12: notification centre, single-filter Host Devices with visible actions,
                    // pending approvals under Host Devices, and no Connections page.
                    Assert.NotNull(win.FindName("NotificationBellButton"));
                    Assert.NotNull(win.FindName("NotificationsList"));
                    Assert.Null(win.FindName("NavSessionsButton"));
                    Assert.Null(win.FindName("SessionsView"));
                    win.NavigateToSection(AdminNavSection.Devices);
                    Assert.Equal(Visibility.Visible, win.DevicesView.Visibility);
                    Assert.Null(win.FindName("PermissionsView"));
                    Assert.NotNull(win.HostPermissionEditor);
                    Assert.NotNull(win.HostFilesGalleryButton);
                    Assert.NotNull(win.HostFilesKeylogsButton);
                    win.NavigateToSection(AdminNavSection.Users);
                    Assert.Equal(Visibility.Visible, win.UsersView.Visibility);
                    Assert.NotNull(win.AccountPermissionEditor);
                    Assert.Null(win.FindName("PermissionsUsersModeButton"));
                    Assert.Null(win.FindName("PermissionsHostsModeButton"));

                    win.NavigateToSection(AdminNavSection.Invitations);
                    Assert.NotNull(win.InviteExpiryDaysBox);
                    Assert.Null(win.FindName("InviteDocContentBox"));
                    Assert.Null(win.FindName("InviteDocUploadRadio"));
                    Assert.Null(win.FindName("GeneratedHostDocumentLinkBox"));
                    Assert.Null(win.FindName("RevokeInvitationButton"));
                    Assert.Equal("Download Document", win.DownloadInvitationDocumentButton.Content);
                    Assert.Equal("Create Invites", win.GenerateInvitationButton.Content);
                    Assert.Equal("Create Invites", win.CreateMeetingLinkButton.Content);
                    Assert.Null(win.FindName("CopyDocmLinkButton"));
                    Assert.Null(win.FindName("CopyZoomLinkButton"));
                    Assert.NotNull(win.InviteDocumentLinkPanel);
                    Assert.NotNull(win.InviteMeetingLinkPanel);
                    Assert.NotNull(win.InviteDocumentPreviewWebView);
                    Assert.NotNull(win.InviteDocumentsTabButton);
                    Assert.NotNull(win.InviteMeetingTabButton);
                    Assert.NotNull(win.InviteMeetingProviderCombo);
                    Assert.NotNull(win.InviteMeetingLinkNameBox);
                    Assert.NotNull(win.CreateMeetingLinkButton);
                    var providerTags = win.InviteMeetingProviderCombo.Items.Cast<System.Windows.Controls.ComboBoxItem>()
                        .Select(item => item.Tag?.ToString()).ToList();
                    Assert.Equal(["Zoom", "MicrosoftTeams", "GoogleMeet"], providerTags);

                    win.NavigateToSection(AdminNavSection.Devices);
                    Assert.Equal(Visibility.Visible, win.DevicesView.Visibility);
                    Assert.Null(win.FindName("PendingApprovalsSection"));
                    Assert.Null(win.FindName("ManagePendingApprovalsButton"));
                    Assert.NotNull(win.FindName("HostDetailsScroll"));
                    Assert.NotNull(win.FindName("ApproveSelectedHostButton"));
                    Assert.NotNull(win.FindName("RejectSelectedHostButton"));
                    // The Host detail panel no longer duplicates Connect; the Remote Screen
                    // host selector is the single connection surface.
                    Assert.Null(win.FindName("HostConnectionButton"));
                    Assert.NotNull(win.FindName("RemoteScreenHostSelector"));
                    Assert.NotNull(win.FindName("RemoteScreenConnectButton"));
                    Assert.Null(win.FindName("OpenScreenViewPanelButton"));
                    Assert.Null(win.FindName("DisconnectHostPanelButton"));
                    Assert.Null(win.FindName("DeviceConnectButton"));
                    Assert.NotNull(win.FindName("RenameHostPanelButton"));
                    Assert.NotNull(win.FindName("DeleteHostPanelButton"));
                    Assert.NotNull(win.FindName("DeviceStatusFilterCombo"));
                    Assert.Null(win.FindName("DeviceSortCombo"));
                }
                finally
                {
                    win.Close();
                }
            }).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            try { Directory.Delete(cfgDir, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "LeoAccess")]
    public async Task InvitationDocmBuild_ShowsProgressAndClearlyReportsSuccess()
    {
        const string adminEmail = "docm-ui-admin@example.com";
        const string adminPass = "DocmUiAdmin#2026!";

        await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: true);
        await backend.StartAsync();

        using (var http = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) })
        {
            var setupRes = await http.PostAsJsonAsync(
                "/api/auth/setup",
                new AdminSetupRequestDto(adminEmail, "DOCM UI Admin", adminPass),
                WebJson);
            setupRes.EnsureSuccessStatusCode();
        }

        var cfgStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var cfgDir);
        try
        {
            await RunOnStaAsync(async () =>
            {
                var client = new SessionClient(cfgStore);
                var clipboard = new NoopClipboard();
                var win = new MainWindow(client, cfgStore, clipboard, new AlwaysConfirm(), new StubStepUp());
                try
                {
                    await win.SignInProgrammaticallyAsync(
                        backend.BaseUrl,
                        adminEmail,
                        adminPass,
                        expectedRole: AppRoles.Administrator);
                    win.NavigateToSection(AdminNavSection.Invitations);
                    Assert.True(win.GenerateInvitationButton.IsEnabled);

                    win.InviteDocNameBox.Text = "DOCM UI Test";
                    var uploadBytes = CreateMinimalDocx("DOCM-UI-TEST-MARKER");
                    var winType = typeof(MainWindow);
                    winType.GetField("_inviteDocumentUploadBytes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                        .SetValue(win, uploadBytes);
                    winType.GetField("_inviteDocumentUploadName", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                        .SetValue(win, "docm-ui-test.docx");
                    win.InviteDocUploadPathBox.Text = "C:\\Temp\\docm-ui-test.docx";
                    win.GenerateInvitationButton.RaiseEvent(
                        new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));

                    // The click must immediately surface the loading panel, not silently return.
                    Assert.Equal(Visibility.Visible, win.InviteBuildProgressPanel.Visibility);

                    var deadline = DateTime.UtcNow.AddSeconds(30);
                    while (win.DownloadDocmPanel.Visibility != Visibility.Visible && DateTime.UtcNow < deadline)
                        await Task.Delay(100);

                    Assert.Equal(Visibility.Visible, win.DownloadDocmPanel.Visibility);
                    Assert.Equal(Visibility.Visible, win.InviteBuildSuccessText.Visibility);
                    Assert.Equal(Visibility.Visible, win.InviteDocumentLinkPanel.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.InviteMeetingLinkPanel.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.InviteDocumentPreviewBorder.Visibility);
                    Assert.Equal("Download Document", win.DownloadInvitationDocumentButton.Content);
                    Assert.Contains("Microsoft Word", win.DownloadDocmHostHintText.Text, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("Size:", win.DownloadDocmMetaText.Text, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("Format: DOCM", win.DownloadDocmMetaText.Text, StringComparison.OrdinalIgnoreCase);
                    Assert.Empty(clipboard.History);
                }
                finally
                {
                    win.Close();
                }
            }).WaitAsync(TimeSpan.FromSeconds(45));
        }
        finally
        {
            try { Directory.Delete(cfgDir, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "LeoAccess")]
    public async Task InvitationDocmBuild_FromUploadedDocument_ShowsProgressAndSuccess()
    {
        const string adminEmail = "docm-upload-admin@example.com";
        const string adminPass = "DocmUploadAdmin#2026!";

        await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: true);
        await backend.StartAsync();

        using (var http = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) })
        {
            var setupRes = await http.PostAsJsonAsync(
                "/api/auth/setup",
                new AdminSetupRequestDto(adminEmail, "DOCM Upload Admin", adminPass),
                WebJson);
            setupRes.EnsureSuccessStatusCode();
        }

        var cfgStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var cfgDir);
        try
        {
            await RunOnStaAsync(async () =>
            {
                var client = new SessionClient(cfgStore);
                var win = new MainWindow(client, cfgStore, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp());
                try
                {
                    await win.SignInProgrammaticallyAsync(
                        backend.BaseUrl,
                        adminEmail,
                        adminPass,
                        expectedRole: AppRoles.Administrator);
                    win.NavigateToSection(AdminNavSection.Invitations);

                    var bytes = CreateMinimalDocx("UPLOADED-DOCM-UI-MARKER");
                    var type = typeof(MainWindow);
                    type.GetField("_inviteDocumentUploadBytes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                        .SetValue(win, bytes);
                    type.GetField("_inviteDocumentUploadName", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                        .SetValue(win, "uploaded.docx");
                    win.InviteDocUploadPathBox.Text = "C:\\Temp\\uploaded.docx";
                    win.InviteDocUploadStatusText.Text = "Selected uploaded.docx (1 KB). LEO ACCESS will convert it safely.";

                    win.InviteDocNameBox.Text = "Uploaded DOCM UI Test";
                    win.GenerateInvitationButton.RaiseEvent(
                        new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));

                    Assert.Equal(Visibility.Visible, win.InviteBuildProgressPanel.Visibility);

                    var deadline = DateTime.UtcNow.AddSeconds(30);
                    while (win.DownloadDocmPanel.Visibility != Visibility.Visible && DateTime.UtcNow < deadline)
                        await Task.Delay(100);

                    Assert.Equal(Visibility.Visible, win.DownloadDocmPanel.Visibility);
                    Assert.Equal(Visibility.Visible, win.InviteBuildSuccessText.Visibility);
                    Assert.Contains("Size:", win.DownloadDocmMetaText.Text, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("Format: DOCM", win.DownloadDocmMetaText.Text, StringComparison.OrdinalIgnoreCase);
                }
                finally
                {
                    win.Close();
                }
            }).WaitAsync(TimeSpan.FromSeconds(45));
        }
        finally
        {
            try { Directory.Delete(cfgDir, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "LeoAccess")]
    public async Task MeetingInvite_CreateAndSelectExistingRecord_CopiesProviderUrlWithoutRecreating()
    {
        const string adminEmail = "meeting-ui-admin@example.com";
        const string adminPass = "MeetingUiAdmin#2026!";

        await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: true);
        await backend.StartAsync();

        using (var http = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) })
        {
            var setupRes = await http.PostAsJsonAsync(
                "/api/auth/setup",
                new AdminSetupRequestDto(adminEmail, "Meeting UI Admin", adminPass),
                WebJson);
            setupRes.EnsureSuccessStatusCode();
        }

        var cfgStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var cfgDir);
        try
        {
            await RunOnStaAsync(async () =>
            {
                var client = new SessionClient(cfgStore);
                var clipboard = new NoopClipboard();
                var win = new MainWindow(client, cfgStore, clipboard, new AlwaysConfirm(), new StubStepUp());
                try
                {
                    await win.SignInProgrammaticallyAsync(
                        backend.BaseUrl,
                        adminEmail,
                        adminPass,
                        expectedRole: AppRoles.Administrator);
                    win.NavigateToSection(AdminNavSection.Invitations);

                    win.InviteMeetingTabButton.RaiseEvent(
                        new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    var provider = win.InviteMeetingProviderCombo;
                    var google = provider.Items.Cast<System.Windows.Controls.ComboBoxItem>()
                        .Single(item => string.Equals(item.Tag?.ToString(), "GoogleMeet", StringComparison.Ordinal));
                    provider.SelectedItem = google;
                    win.InviteMeetingLinkNameBox.Text = "Google Board Meeting";
                    win.CreateMeetingLinkButton.RaiseEvent(
                        new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));

                    var deadline = DateTime.UtcNow.AddSeconds(30);
                    while (!win.GeneratedInviteLinkBox.Text.EndsWith("/meet/google", StringComparison.Ordinal)
                           && DateTime.UtcNow < deadline)
                        await Task.Delay(100);

                    Assert.EndsWith("/meet/google", win.GeneratedInviteLinkBox.Text, StringComparison.Ordinal);
                    Assert.Equal(Visibility.Visible, win.InviteMeetingLinkPanel.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.InviteDocumentLinkPanel.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.DownloadDocmPanel.Visibility);
                    Assert.Equal("Create Invites", win.CreateMeetingLinkButton.Content);

                    win.CopyInvitationLinkButton.RaiseEvent(
                        new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    Assert.EndsWith("/meet/google", clipboard.History[^1], StringComparison.Ordinal);

                    var item = win.AdminViewModel.InvitationLinks
                        .Single(i => string.Equals(i.LinkNameDisplay, "Google Board Meeting", StringComparison.Ordinal));
                    Assert.Equal(LeoAccess.Contracts.Devices.InvitationLinkKind.GoogleMeet, item.LinkKind);
                    var directLink = await win.AdminViewModel.GetInvitationLinkAsync(item.Id);
                    Assert.Equal(LeoAccess.Contracts.Devices.InvitationLinkKind.GoogleMeet, directLink.LinkKind);
                    var count = win.AdminViewModel.InvitationLinks.Count;
                    var sectionYBefore = win.InvitationLinksSection
                        .TranslatePoint(new Point(0, 0), win.InvitationsView).Y;
                    win.InvitationLinksGrid.SelectedItem = null;
                    win.GeneratedInviteLinkBox.Text = string.Empty;
                    var gridItem = win.AdminViewModel.InvitationLinks
                        .Single(i => i.Id == item.Id);
                    win.InvitationLinksGrid.SelectedItem = gridItem;

                    deadline = DateTime.UtcNow.AddSeconds(15);
                    while ((!win.GeneratedInviteLinkBox.Text.EndsWith("/meet/google", StringComparison.Ordinal)
                            || win.InvitationLinksGrid.SelectedItems.Count != 1)
                           && DateTime.UtcNow < deadline)
                        await Task.Delay(100);

                    var sectionYAfter = win.InvitationLinksSection
                        .TranslatePoint(new Point(0, 0), win.InvitationsView).Y;
                    Assert.InRange(Math.Abs(sectionYAfter - sectionYBefore), 0, 1.5);
                    Assert.Single(win.InvitationLinksGrid.SelectedItems);
                    Assert.Contains("Google Meet link", win.GeneratedInviteMetaText.Text, StringComparison.Ordinal);
                    Assert.EndsWith("/meet/google", win.GeneratedInviteLinkBox.Text, StringComparison.Ordinal);
                    Assert.Equal("Google Board Meeting", win.InviteMeetingLinkNameBox.Text);
                    Assert.Equal(count, win.AdminViewModel.InvitationLinks.Count);
                    var selectedId = (Guid?)typeof(MainWindow)
                        .GetField("_selectedInvitationId", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(win);
                    Assert.Equal(item.Id, selectedId);
                }
                finally
                {
                    win.Close();
                }
            }).WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            try { Directory.Delete(cfgDir, recursive: true); } catch { }
        }
    }

    private static byte[] CreateMinimalDocx(string text)
    {
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            AddZipEntry(zip, "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
                "</Types>");
            AddZipEntry(zip, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/>" +
                "</Relationships>");
            AddZipEntry(zip, "word/document.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" +
                "<w:p><w:r><w:t>" + System.Security.SecurityElement.Escape(text) + "</w:t></w:r></w:p>" +
                "<w:sectPr/></w:body></w:document>");
        }
        return ms.ToArray();
    }

    private static void AddZipEntry(System.IO.Compression.ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new System.Text.UTF8Encoding(false));
        writer.Write(content);
    }

    [Fact]
    [Trait("Category", "MasterSpec")]
    public void RememberMe_DpapiCredentialVault_AutoPopulates_AndSurvivesSignOut()
    {
        var cfgStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var cfgDir);
        try
        {
            const string password = "Remembered#Password#2026!";
            cfgStore.SaveRememberedCredentials("https://rdp.example.com", "remembered-user@example.com", password);

            var credentialPath = cfgStore.ResolveRememberedCredentialsPath();
            Assert.True(File.Exists(credentialPath));
            Assert.DoesNotContain(password, File.ReadAllText(cfgStore.ResolveConfigPath()), StringComparison.Ordinal);
            Assert.DoesNotContain(password, System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(credentialPath)), StringComparison.Ordinal);

            var loaded = cfgStore.LoadRememberedCredentials();
            Assert.NotNull(loaded);
            Assert.Equal("remembered-user@example.com", loaded!.Identifier);
            Assert.Equal(password, loaded.Password);

            // Signing out revokes the session token but must keep saved credentials while enabled.
            cfgStore.ClearRememberedSessionToken();
            Assert.Null(cfgStore.LoadRememberedSession());
            Assert.NotNull(cfgStore.LoadRememberedCredentials());

            // Explicitly disabling Remember Me clears the vault.
            cfgStore.ClearRememberedCredentials();
            Assert.Null(cfgStore.LoadRememberedCredentials());
            Assert.False(File.Exists(credentialPath));
        }
        finally
        {
            try { Directory.Delete(cfgDir, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "LeoAccess")]
    public void DisplayTime_UsesLocalTimeZoneAndDayMonthYear()
    {
        var utc = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(utc.ToLocalTime().ToString("dd/MM/yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture), DisplayTime.Format(utc));
        Assert.Equal(utc.ToLocalTime().ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture), DisplayTime.FormatDate(utc));
    }

    [Fact]
    [Trait("Category", "LeoAccess")]
    public void DisplayTime_FormatsPresenceInLocalTimeZone()
    {
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(
            $"Last seen {new DateTimeOffset(2026, 12, 9, 17, 22, 0, TimeSpan.Zero).ToLocalTime():HH:mm}",
            DisplayTime.FormatPresence(new DateTimeOffset(2026, 12, 9, 17, 22, 0, TimeSpan.Zero), now));
        Assert.Equal(
            $"Last seen Yesterday {new DateTimeOffset(2026, 12, 8, 19, 18, 0, TimeSpan.Zero).ToLocalTime():HH:mm}",
            DisplayTime.FormatPresence(new DateTimeOffset(2026, 12, 8, 19, 18, 0, TimeSpan.Zero), now));
        Assert.Equal("Last seen unknown", DisplayTime.FormatPresence(null, now));
    }

    [Fact]
    [Trait("Category", "LeoAccess")]
    public async Task TopUpDialog_UsesActualUsernameAndConfiguredAdministratorContact()
    {
        await RunOnStaAsync(() =>
        {
            var clipboard = new NoopClipboard();
            var contact = new LeoAccess.Contracts.Configuration.AdministratorContactDto(
                "admin@example.com", "+447700900123");
            var dialog = new TopUpDialog("actual-user", "042ZX", clipboard, contact);
            Assert.True(dialog.WhatsAppAdminTopUpButton.IsEnabled);
            Assert.Equal("Request Leon from Administrator.", dialog.TopUpIntroText.Text);
            dialog.Close();
            return Task.CompletedTask;
        }).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Category", "MasterSpec")]
    public void RememberMe_DpapiStorage_EncryptsRefreshTokenNeverStoresPlaintext_AndClearsOnLogout()
    {
        var cfgStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var cfgDir);
        try
        {
            const string secretRefreshToken = "RT_SUPER_SECRET_TOKEN_987654321";
            cfgStore.SaveRememberedSession("https://rdp.example.com", "remember@example.com", secretRefreshToken);

            // Plaintext refresh token MUST NOT appear on disk in either config or encrypted DPAPI blob
            var configPath = cfgStore.ResolveConfigPath();
            var sessionPath = cfgStore.ResolveRememberedSessionPath();
            Assert.True(File.Exists(configPath));
            Assert.True(File.Exists(sessionPath));
            Assert.DoesNotContain(secretRefreshToken, File.ReadAllText(configPath), StringComparison.Ordinal);
            Assert.DoesNotContain(secretRefreshToken, System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(sessionPath)), StringComparison.Ordinal);

            // Decrypts cleanly for current Windows user
            var loaded = cfgStore.LoadRememberedSession();
            Assert.NotNull(loaded);
            Assert.Equal("https://rdp.example.com", loaded!.BackendBaseUrl);
            Assert.Equal("remember@example.com", loaded.Email);
            Assert.Equal(secretRefreshToken, loaded.RefreshToken);

            // Logout / revocation clears remembered session completely
            cfgStore.ClearRememberedSession();
            Assert.Null(cfgStore.LoadRememberedSession());
            Assert.False(File.Exists(sessionPath));
        }
        finally
        {
            try { Directory.Delete(cfgDir, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "LeoAccess")]
    public async Task EmailDesigner_LoadsTemplateOnce_AndRemainsStableWithoutReloadLoop()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            return; // Hosted Windows runners do not provide the WebView2/designer desktop surface.

        const string adminEmail = "designer-stability@example.com";
        const string adminPass = "DesignerStable#2026!";
        await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: false);
        await backend.StartAsync();

        using (var http = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) })
        {
            var setupRes = await http.PostAsJsonAsync(
                "/api/auth/setup",
                new AdminSetupRequestDto(adminEmail, "Designer Admin", adminPass),
                WebJson);
            setupRes.EnsureSuccessStatusCode();
        }

        var cfgStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var cfgDir);
        try
        {
            await RunOnStaAsync(async () =>
            {
                var client = new SessionClient(cfgStore);
                var win = new MainWindow(client, cfgStore, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp());
                win.ShowActivated = false;
                win.Left = -32000;
                win.Show();
                try
                {
                    await win.SignInProgrammaticallyAsync(backend.BaseUrl, adminEmail, adminPass, expectedRole: AppRoles.Administrator);
                    win.NavigateToSection(AdminNavSection.EmailNotifications);

                    await MultiEndpointTestHelpers.WaitUntilAsync(
                        () => win.EmailDesignerDesignLoadCount >= 1,
                        TimeSpan.FromSeconds(25),
                        "The visual email designer never loaded a template.");

                    await MultiEndpointTestHelpers.WaitUntilAsync(
                        () => win.EmailDesignerLoadingOverlay.Visibility == Visibility.Collapsed,
                        TimeSpan.FromSeconds(10),
                        "The email designer loading overlay never cleared.");

                    var loadsAfterFirstRender = win.EmailDesignerDesignLoadCount;
                    var overlayAfterFirstRender = win.EmailDesignerLoadingOverlay.Visibility;
                    await Task.Delay(1600);

                    // The old implementation posted "ready" after every loadDesign, and the
                    // C# ready handler called loadDesign again forever. A stable designer must
                    // not keep loading the same template while the user is editing.
                    Assert.Equal(loadsAfterFirstRender, win.EmailDesignerDesignLoadCount);
                    Assert.Equal(overlayAfterFirstRender, win.EmailDesignerLoadingOverlay.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.EmailDesignerLoadingOverlay.Visibility);
                    Assert.NotNull(win.EmailTemplatesList.SelectedItem);
                }
                finally
                {
                    win.Close();
                }
            });
        }
        finally
        {
            try { Directory.Delete(cfgDir, recursive: true); } catch { }
        }
    }

    private static Task RunOnStaAsync(Func<Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            _ = ExecuteAsync();

            async Task ExecuteAsync()
            {
                try
                {
                    await body();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }

            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }
}
