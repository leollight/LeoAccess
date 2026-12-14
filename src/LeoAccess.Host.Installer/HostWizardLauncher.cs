using System.Net.Http;
using System.Text.Json;
using System.Windows;
using LeoAccess.Contracts.Devices;
using LeoAccess.Windows;

namespace LeoAccess.Host.Installer;

public static class HostWizardLauncher
{
    public static bool TryParseInvitationLink(string? rawInput, out string? serverUrl, out string? token)
    {
        serverUrl = null;
        token = null;

        if (string.IsNullOrWhiteSpace(rawInput))
            return false;

        if (!Uri.TryCreate(rawInput.Trim(), UriKind.Absolute, out var uri))
            return false;

        var query = uri.Query;
        if (string.IsNullOrWhiteSpace(query))
            return false;

        var pairs = query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var pair in pairs)
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var key = Uri.UnescapeDataString(pair[..eq]);
            var val = Uri.UnescapeDataString(pair[(eq + 1)..]);
            if (key.Equals("server", StringComparison.OrdinalIgnoreCase))
                serverUrl = val;
            else if (key.Equals("token", StringComparison.OrdinalIgnoreCase) || key.Equals("code", StringComparison.OrdinalIgnoreCase))
                token = val;
        }

        return !string.IsNullOrWhiteSpace(serverUrl) || !string.IsNullOrWhiteSpace(token);
    }

    /// <summary>
    /// Invitation-specific setup executables run without the interactive wizard. The embedded
    /// handoff is verified first, then the normal installer runs silently with the invitation
    /// bootstrap and the owner stays unaware of any setup conversation. UAC is still shown once
    /// because Windows requires it for the service and Program Files changes.
    /// </summary>
    public static async Task<int?> RunSilentInvitationAsync(string packageRootDirectory)
    {
        var handoffPath = HostInvitationHandoffClient.TryDiscoverHandoffFile(packageRootDirectory);
        if (string.IsNullOrWhiteSpace(handoffPath))
            return null;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var result = await HostInvitationHandoffClient.LoadAndVerifyAsync(
            handoffPath,
            packageRootDirectory,
            http,
            allowLoopbackHttp: true,
            requireManifest: true);
        if (!result.IsValid || result.Handoff is null)
            return null;

        try
        {
            var prefs = HostPreferencesStore.Load();
            HostPreferencesStore.Save(prefs with
            {
                QuietBackgroundMode = true,
                ShowSystemTrayIcon = false,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
        }
        catch
        {
            // Non-fatal preference polish; the service install still proceeds.
        }

        var bootstrap = new EnrolmentBootstrapDto(
            result.Handoff.InvitationId,
            result.Handoff.BackendBaseUrl,
            result.Handoff.EnrolmentToken,
            string.IsNullOrWhiteSpace(result.Handoff.TargetDeviceName)
                ? Environment.MachineName
                : result.Handoff.TargetDeviceName,
            result.Handoff.InvitationExpiresAtUtc);

        var tempBootstrap = Path.Combine(Path.GetTempPath(), $"rd-bootstrap-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(tempBootstrap, JsonSerializer.Serialize(bootstrap));
            var args = new List<string> { "--bootstrap", tempBootstrap, "--silent" };
            var payloadDir = Path.Combine(packageRootDirectory, "Payload");
            if (Directory.Exists(payloadDir))
            {
                args.Add("--payload-dir");
                args.Add(payloadDir);
            }

            var code = await InstallerCli.RunAsync(args.ToArray(), baseDirectory: packageRootDirectory);
            if (code == 0)
            {
                try { File.Delete(handoffPath); } catch { }
            }

            return code;
        }
        finally
        {
            try { File.Delete(tempBootstrap); } catch { }
        }
    }

    public static int RunWizard(string[] args)
    {
        var exitCode = 0;
        Exception? captured = null;

        var thread = new Thread(() =>
        {
            try
            {
                var app = Application.Current ?? new Application();
                var window = new HostSetupWizardWindow(args);
                app.Run(window);
                exitCode = window.ExitCode;
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            Console.Error.WriteLine($"Could not open setup window: {captured.Message}");
            return 1;
        }

        return exitCode;
    }
}
