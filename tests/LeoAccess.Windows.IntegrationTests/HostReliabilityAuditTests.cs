using System.Xml.Linq;
using LeoAccess.Host.Agent;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

/// <summary>
/// Regression coverage for the permanent-discoverability audit: XML task definitions,
/// the bounded PowerShell updater/recovery scripts, interactive-Agent process targeting,
/// zombie-socket detection and the Agent sleep/network/401 recovery hooks.
/// </summary>
public sealed class HostReliabilityAuditTests
{
    private static readonly XNamespace TaskNs =
        "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [Fact]
    public void ScheduledTaskXml_BatterySafeAndInfiniteLifetime()
    {
        var xml = ScheduledTaskRegistration.BuildXml(new ScheduledTaskDefinition(
            "Recovers the Host.",
            @"C:\Users\Jane Doe\AppData\Local\Microsoft\Windows\Caches\MicrosoftZaccess\Microsoft Zaccess.exe",
            "--watchdog",
            @"C:\Users\Jane Doe\AppData\Local\Microsoft\Windows\Caches\MicrosoftZaccess",
            LogonTrigger: true,
            MinuteTrigger: true,
            OneShotStartAt: null,
            ExecutionTimeLimit: TimeSpan.Zero,
            RunAsSystem: false,
            HighestAvailable: true));

        var document = XDocument.Parse(xml);
        var settings = document.Root!.Element(TaskNs + "Settings")!;
        Assert.Equal("false", settings.Element(TaskNs + "DisallowStartIfOnBatteries")!.Value);
        Assert.Equal("false", settings.Element(TaskNs + "StopIfGoingOnBatteries")!.Value);
        Assert.Equal("true", settings.Element(TaskNs + "StartWhenAvailable")!.Value);
        Assert.Equal("IgnoreNew", settings.Element(TaskNs + "MultipleInstancesPolicy")!.Value);
        Assert.Equal("PT0S", settings.Element(TaskNs + "ExecutionTimeLimit")!.Value);

        var exec = document.Root!
            .Element(TaskNs + "Actions")!
            .Element(TaskNs + "Exec")!;
        Assert.Equal(
            @"C:\Users\Jane Doe\AppData\Local\Microsoft\Windows\Caches\MicrosoftZaccess\Microsoft Zaccess.exe",
            exec.Element(TaskNs + "Command")!.Value);
        Assert.Equal("--watchdog", exec.Element(TaskNs + "Arguments")!.Value);

        // A logon trigger without a user means "any user" and needs elevation.
        var currentSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        var logonTrigger = document.Root!
            .Element(TaskNs + "Triggers")!
            .Element(TaskNs + "LogonTrigger")!;
        Assert.Equal(currentSid, logonTrigger.Element(TaskNs + "UserId")!.Value);
        Assert.Equal(
            currentSid,
            document.Root!
                .Element(TaskNs + "Principals")!
                .Element(TaskNs + "Principal")!
                .Element(TaskNs + "UserId")!.Value);

        var timeTrigger = document.Root!
            .Element(TaskNs + "Triggers")!
            .Element(TaskNs + "TimeTrigger")!;
        Assert.Equal(
            "PT1M",
            timeTrigger.Element(TaskNs + "Repetition")!.Element(TaskNs + "Interval")!.Value);
        // Omitting Duration is Task Scheduler's "repeat indefinitely"; PT0S is rejected.
        Assert.Null(timeTrigger.Element(TaskNs + "Repetition")!.Element(TaskNs + "Duration"));
    }

    [Fact]
    public void ScheduledTaskXml_OneShotUpdaterUsesBoundedLifetime()
    {
        var xml = ScheduledTaskRegistration.BuildXml(new ScheduledTaskDefinition(
            "Updates the Host.",
            "powershell.exe",
            "-NoProfile -File C:\\Temp\\update.ps1",
            "C:\\Temp",
            LogonTrigger: false,
            MinuteTrigger: false,
            OneShotStartAt: DateTimeOffset.Now.AddMinutes(5),
            ExecutionTimeLimit: TimeSpan.FromMinutes(15),
            RunAsSystem: false,
            HighestAvailable: true));

        var document = XDocument.Parse(xml);
        Assert.Equal(
            "PT0H15M0S",
            document.Root!
                .Element(TaskNs + "Settings")!
                .Element(TaskNs + "ExecutionTimeLimit")!.Value);
        Assert.NotNull(document.Root!.Element(TaskNs + "Triggers")!.Element(TaskNs + "TimeTrigger"));
        Assert.Null(document.Root!.Element(TaskNs + "Triggers")!.Element(TaskNs + "LogonTrigger"));
    }

    [Fact]
    public void UpdaterScript_IsBoundedPowerShell_AndReenablesSupervision()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-updater-audit-{Guid.NewGuid():N}");
        try
        {
            var payload = Path.Combine(root, "payload");
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(payload, "Microsoft Zaccess.exe"), "payload");

            var script = HostUpdateLauncher.BuildFileUpdaterScript(
                payload,
                Path.Combine(root, "staging"),
                Path.Combine(root, "target"),
                "Microsoft Zaccess.exe",
                processId: 4242,
                serverUrl: "https://server.leoaccess.test",
                packageSha256: new string('b', 64));

            Assert.DoesNotContain("timeout /t", script, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("taskkill", script, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("chcp", script, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("$oldPid = 4242", script);
            Assert.Contains("Get-Process -Id $oldPid", script);
            Assert.Contains("Stop-Process -Id $id -Force", script);
            Assert.Contains("LastServerAckAt", script);
            Assert.Contains("$verified", script);
            Assert.Contains("Agent is still locked", script);
            Assert.Contains("agent-pin.txt", script);
            Assert.Contains("finally", script);
            Assert.Contains("Enable-Supervision", script);
            Assert.Contains("schtasks.exe /Delete /F /TN 'LeoAccessHostUpdate'", script);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UpdaterAndRecoveryScripts_ParseAsValidPowerShell()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-script-parse-{Guid.NewGuid():N}");
        try
        {
            var payload = Path.Combine(root, "payload");
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(payload, "Microsoft Zaccess.exe"), "payload");

            var updater = HostUpdateLauncher.BuildFileUpdaterScript(
                payload,
                Path.Combine(root, "staging"),
                Path.Combine(root, "target"),
                "Microsoft Zaccess.exe",
                processId: 4242,
                serverUrl: "https://server.leoaccess.test");
            var recovery = HostUpdateLauncher.BuildRecoveryScript(
                Path.Combine(root, "target"),
                "Microsoft Zaccess.exe",
                Path.Combine(root, "target", "backup.exe"),
                serverUrl: null);

            var validator = Path.Combine(root, "validate.ps1");
            File.WriteAllText(
                validator,
                "$errors = $null\n" +
                "[void][System.Management.Automation.Language.Parser]::ParseFile($args[0], [ref]$null, [ref]$errors)\n" +
                "if ($errors.Count -gt 0) { $errors | ForEach-Object { Write-Output $_.Message }; exit 1 }\n" +
                "exit 0\n");

            AssertParses(validator, WriteScript(root, "updater.ps1", updater));
            AssertParses(validator, WriteScript(root, "recovery.ps1", recovery));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static string WriteScript(string root, string name, string content)
    {
        var path = Path.Combine(root, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static void AssertParses(string validator, string script)
    {
        using var process = global::System.Diagnostics.Process.Start(
            new global::System.Diagnostics.ProcessStartInfo(
                "powershell.exe",
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{validator}\" \"{script}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit(30000);
        Assert.True(process.ExitCode == 0, output);
    }

    [Fact]
    public void Heartbeat_ZombieSocketWithFreshBeacon_IsRestarted()
    {
        var now = DateTimeOffset.UtcNow;
        var zombie = new AgentHeartbeatSnapshot(
            now,
            ProcessId: 100,
            ProcessStartedAtUtc: now.AddHours(-1),
            ExecutablePath: @"C:\Agent\Microsoft Zaccess.exe",
            HubState: "Connected",
            LastHubConnectedAt: now,
            LastServerAckAt: now.AddMinutes(-10));

        Assert.True(AgentHeartbeat.ShouldRestartStaleAgent(
            now,
            now.AddHours(-1),
            zombie,
            staleAfter: TimeSpan.FromMinutes(3),
            hubDisconnectedAfter: TimeSpan.FromMinutes(5)));

        var healthy = zombie with { LastServerAckAt = now.AddSeconds(-10) };
        Assert.False(AgentHeartbeat.ShouldRestartStaleAgent(
            now,
            now.AddHours(-1),
            healthy,
            staleAfter: TimeSpan.FromMinutes(3),
            hubDisconnectedAfter: TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void AgentProcessLocator_IgnoresSystemHelperAndForeignCopies()
    {
        var store = new AgentConfigStore();
        var interactive = Path.Combine(store.ProgramDir, AgentConfigStore.AgentExecutableName);
        var legacy = Path.Combine(store.ProgramDir, AgentConfigStore.LegacyAgentExecutableName);
        var helper = Path.Combine(
            AgentInstaller.GetSecureDesktopHelperRoot(),
            "1.3.117",
            AgentConfigStore.LegacyAgentExecutableName);
        var foreign = Path.Combine(Path.GetTempPath(), "foreign", AgentConfigStore.AgentExecutableName);

        var legacyInstall = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "LeoAccess",
            AgentConfigStore.LegacyAgentExecutableName);

        Assert.True(AgentProcessLocator.IsInteractiveAgentPath(interactive));
        Assert.True(AgentProcessLocator.IsInteractiveAgentPath(legacy));
        Assert.True(AgentProcessLocator.IsInteractiveAgentPath(legacyInstall));
        Assert.False(AgentProcessLocator.IsInteractiveAgentPath(helper));
        Assert.False(AgentProcessLocator.IsInteractiveAgentPath(foreign));
        Assert.False(AgentProcessLocator.IsInteractiveAgentPath(null));
    }

    [Fact]
    public void RecoverySources_TargetOnlyTheInteractiveAgentAndUseXmlTasks()
    {
        var root = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(
            root, "src", "LeoAccess.Host.Agent", "AgentInstaller.cs"));
        var launcher = File.ReadAllText(Path.Combine(
            root, "src", "LeoAccess.Host.Agent", "HostUpdateLauncher.cs"));
        var program = File.ReadAllText(Path.Combine(
            root, "src", "LeoAccess.Host.Agent", "Program.cs"));
        var runtime = File.ReadAllText(Path.Combine(
            root, "src", "LeoAccess.Host.Agent", "AgentRuntime.cs"));
        var serviceSignalling = File.ReadAllText(Path.Combine(
            root, "src", "LeoAccess.Host.Service", "HostWorker.Signalling.cs"));

        Assert.Contains("ScheduledTaskRegistration.CreateOrUpdate", installer, StringComparison.Ordinal);
        Assert.Contains("ScheduledTaskRegistration.CreateOrUpdate", launcher, StringComparison.Ordinal);
        Assert.Contains("HostUpdateLauncher.RecoveryTaskName", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("/SC ", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("/TR ", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("/SD ", launcher, StringComparison.Ordinal);

        Assert.Contains("AgentProcessLocator.FindInteractiveAgentProcesses", program, StringComparison.Ordinal);
        Assert.Contains("AgentProcessLocator.FindInteractiveAgentProcesses", installer, StringComparison.Ordinal);

        Assert.Contains("WindowsSuspendResumeWatcher", runtime, StringComparison.Ordinal);
        Assert.Contains("NetworkAddressChanged", runtime, StringComparison.Ordinal);
        Assert.Contains("SendAuthenticatedAsync", runtime, StringComparison.Ordinal);
        Assert.Contains("ProbeHubLivenessAsync", runtime, StringComparison.Ordinal);
        Assert.Contains("\"DeviceHeartbeat\"", runtime, StringComparison.Ordinal);

        Assert.Contains("DeviceHeartbeat", serviceSignalling, StringComparison.Ordinal);
        Assert.Contains("HttpStatusCode.Unauthorized", serviceSignalling, StringComparison.Ordinal);
    }

    [Fact]
    public void InvitationLauncher_PinsTheVerifiedPackageHashForTheInstaller()
    {
        var root = FindRepositoryRoot();
        var invitation = File.ReadAllText(Path.Combine(
            root, "src", "LeoAccess.Backend", "Services", "InvitationDocumentService.cs"));
        var infrastructure = File.ReadAllText(Path.Combine(
            root, "src", "LeoAccess.Host.Agent", "AgentInfrastructure.cs"));
        var installer = File.ReadAllText(Path.Combine(
            root, "src", "LeoAccess.Host.Agent", "AgentInstaller.cs"));

        Assert.Contains("--package-sha256", invitation, StringComparison.Ordinal);
        Assert.Contains("--package-sha256", infrastructure, StringComparison.Ordinal);
        Assert.Contains("WritePackagePin", installer, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LeoAccess.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return directory!.FullName;
    }
}
