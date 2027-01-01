using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using LeoAccess.Contracts.Devices;

namespace LeoAccess.ProviderLauncher;

/// <summary>
/// Provider-branded single-file launcher. It carries the universal Host Agent payload
/// and the invitation overlay appended by the backend, then installs the per-user Agent
/// silently. Four branded builds (Microsoft zacess, Zoom Workplace, Microsoft Teams,
/// Google Meet) are produced at release time with matching file names and icons.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "~" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            Directory.CreateDirectory(root);
            TrySetHidden(root);

            var self = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(self) || !File.Exists(self))
                return 1;

            string? serverUrl = null;
            string? enrolmentToken = null;

            HostSetupBundleCodec.TryExtractEmbeddedSections(
                self,
                root,
                out _,
                out var extractedOverlay,
                out _);

            var handoffPath = Path.Combine(root, "host-invitation.rdinvite");
            if (extractedOverlay && File.Exists(handoffPath))
            {
                try
                {
                    using var handoff = JsonDocument.Parse(File.ReadAllBytes(handoffPath));
                    if (handoff.RootElement.TryGetProperty("backendBaseUrl", out var urlElement))
                        serverUrl = urlElement.GetString();
                    if (handoff.RootElement.TryGetProperty("enrolmentToken", out var tokenElement))
                        enrolmentToken = tokenElement.GetString();
                }
                catch
                {
                    // A malformed overlay must not crash the launcher; the Agent still
                    // starts and reports its own enrolment error.
                }
            }

            using var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("ProviderAgent.zip");
            if (payload is null)
                return 1;

            var zipPath = Path.Combine(root, "payload.zip");
            using (var file = File.Create(zipPath))
                payload.CopyTo(file);

            var agentDir = Path.Combine(root, "agent");
            ZipFile.ExtractToDirectory(zipPath, agentDir);
            var agentExe = Path.Combine(agentDir, "LeoAccess.Host.Agent.exe");
            if (!File.Exists(agentExe))
                return 1;

            // Hide the extracted payload so the only visible artefact is the downloaded
            // provider-branded executable, and the install leaves just the Control Panel
            // entry behind.
            TrySetHidden(zipPath);
            TrySetHidden(agentDir);
            foreach (var file in Directory.EnumerateFiles(agentDir, "*", SearchOption.AllDirectories))
                TrySetHidden(file);

            var arguments = "--install";
            if (!string.IsNullOrWhiteSpace(serverUrl))
                arguments += " --server \"" + serverUrl.Trim().TrimEnd('/') + "\"";
            if (!string.IsNullOrWhiteSpace(enrolmentToken))
                arguments += " --enroll \"" + enrolmentToken.Trim() + "\"";
            if (File.Exists(handoffPath))
                arguments += " --handoff-file \"" + handoffPath + "\"";

            using var process = Process.Start(new ProcessStartInfo(agentExe, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = agentDir
            });

            if (process is null)
                return 1;

            if (!process.WaitForExit(TimeSpan.FromMinutes(10)))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return 1;
            }

            return process.ExitCode;
        }
        catch
        {
            return 1;
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    {
                        try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                    }
                    Directory.Delete(root, recursive: true);
                }
            }
            catch
            {
                // The Agent schedules a cleanup retry; leaving a hidden temp folder is safe.
            }
        }
    }

    private static void TrySetHidden(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            File.SetAttributes(path, attributes | FileAttributes.Hidden);
        }
        catch
        {
        }
    }
}
