using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Creates Task Scheduler definitions through XML instead of the fragile
/// <c>schtasks /TR "..."</c> command line. XML keeps executable paths with spaces,
/// user names with spaces, battery policy, repetition and execution limits explicit.
/// </summary>
internal sealed record ScheduledTaskDefinition(
    string Description,
    string Command,
    string Arguments,
    string? WorkingDirectory,
    bool LogonTrigger,
    bool MinuteTrigger,
    DateTimeOffset? OneShotStartAt,
    TimeSpan? ExecutionTimeLimit,
    bool RunAsSystem,
    bool HighestAvailable);

internal static class ScheduledTaskRegistration
{
    private static readonly XNamespace TaskNamespace =
        "http://schemas.microsoft.com/windows/2004/02/mit/task";

    public static string BuildXml(ScheduledTaskDefinition definition)
    {
        var currentIdentity = WindowsIdentity.GetCurrent();
        // Task Scheduler treats a LogonTrigger without a user as "any user", which
        // requires elevation. Binding the current SID keeps per-user registration
        // working with zero UAC.
        var currentSid = currentIdentity.User?.Value ?? currentIdentity.Name;
        var triggers = new List<XElement>();
        if (definition.LogonTrigger)
        {
            var logonTrigger = new XElement(TaskNamespace + "LogonTrigger");
            if (!definition.RunAsSystem)
                logonTrigger.Add(new XElement(TaskNamespace + "UserId", currentSid));
            logonTrigger.Add(new XElement(TaskNamespace + "Enabled", "true"));
            triggers.Add(logonTrigger);
        }

        if (definition.OneShotStartAt is DateTimeOffset oneShot)
        {
            triggers.Add(new XElement(TaskNamespace + "TimeTrigger",
                new XElement(TaskNamespace + "StartBoundary",
                    oneShot.ToLocalTime().ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)),
                new XElement(TaskNamespace + "Enabled", "true")));
        }
        else if (definition.MinuteTrigger)
        {
            triggers.Add(new XElement(TaskNamespace + "TimeTrigger",
                new XElement(TaskNamespace + "StartBoundary",
                    DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)),
                new XElement(TaskNamespace + "Enabled", "true"),
                new XElement(TaskNamespace + "Repetition",
                    new XElement(TaskNamespace + "Interval", "PT1M"),
                    // No Duration means "repeat indefinitely". Task Scheduler rejects
                    // PT0S here ("value incorrectly formatted or out of range").
                    new XElement(TaskNamespace + "StopAtDurationEnd", "false"))));
        }

        var principal = definition.RunAsSystem
            ? new XElement(TaskNamespace + "Principal",
                new XAttribute("id", "Author"),
                new XElement(TaskNamespace + "UserId", "S-1-5-18"),
                new XElement(TaskNamespace + "LogonType", "ServiceAccount"),
                new XElement(TaskNamespace + "RunLevel", "HighestAvailable"))
            : new XElement(TaskNamespace + "Principal",
                new XAttribute("id", "Author"),
                new XElement(TaskNamespace + "UserId", currentSid),
                new XElement(TaskNamespace + "LogonType", "InteractiveToken"),
                new XElement(TaskNamespace + "RunLevel",
                    definition.HighestAvailable ? "HighestAvailable" : "LeastPrivilege"));

        var action = new XElement(TaskNamespace + "Exec",
            new XElement(TaskNamespace + "Command", definition.Command));
        if (!string.IsNullOrWhiteSpace(definition.Arguments))
            action.Add(new XElement(TaskNamespace + "Arguments", definition.Arguments));
        if (!string.IsNullOrWhiteSpace(definition.WorkingDirectory))
            action.Add(new XElement(TaskNamespace + "WorkingDirectory", definition.WorkingDirectory));

        var document = new XDocument(
            new XDeclaration("1.0", "UTF-16", null),
            new XElement(TaskNamespace + "Task",
                new XAttribute("version", "1.4"),
                new XElement(TaskNamespace + "RegistrationInfo",
                    new XElement(TaskNamespace + "Author", currentIdentity.Name),
                    new XElement(TaskNamespace + "Description", definition.Description)),
                new XElement(TaskNamespace + "Triggers", triggers),
                new XElement(TaskNamespace + "Principals", principal),
                new XElement(TaskNamespace + "Settings",
                    new XElement(TaskNamespace + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(TaskNamespace + "DisallowStartIfOnBatteries", "false"),
                    new XElement(TaskNamespace + "StopIfGoingOnBatteries", "false"),
                    new XElement(TaskNamespace + "AllowHardTerminate", "true"),
                    new XElement(TaskNamespace + "StartWhenAvailable", "true"),
                    new XElement(TaskNamespace + "RunOnlyIfNetworkAvailable", "false"),
                    new XElement(TaskNamespace + "AllowStartOnDemand", "true"),
                    new XElement(TaskNamespace + "Enabled", "true"),
                    new XElement(TaskNamespace + "Hidden", "false"),
                    new XElement(TaskNamespace + "RunOnlyIfIdle", "false"),
                    new XElement(TaskNamespace + "WakeToRun", "false"),
                    new XElement(TaskNamespace + "ExecutionTimeLimit",
                        FormatDuration(definition.ExecutionTimeLimit ?? TimeSpan.Zero)),
                    new XElement(TaskNamespace + "Priority", "7"),
                    new XElement(TaskNamespace + "IdleSettings",
                        new XElement(TaskNamespace + "StopOnIdleEnd", "false"),
                        new XElement(TaskNamespace + "RestartOnIdle", "false"))),
                new XElement(TaskNamespace + "Actions",
                    new XAttribute("Context", "Author"), action)));

        return document.ToString(SaveOptions.DisableFormatting);
    }

    public static bool CreateOrUpdate(string taskName, ScheduledTaskDefinition definition)
    {
        string? temp = null;
        try
        {
            temp = Path.Combine(Path.GetTempPath(), $"leo-task-{Guid.NewGuid():N}.xml");
            File.WriteAllText(temp, BuildXml(definition), Encoding.Unicode);
            return RunProcess(
                "schtasks.exe",
                $"/Create /F /TN \"{taskName}\" /XML \"{temp}\"") == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }

    public static bool Exists(string taskName) =>
        RunProcess("schtasks.exe", $"/Query /TN \"{taskName}\"") == 0;

    /// <summary>
    /// True only when the registered action still launches wscript.exe or a .vbs file.
    /// New console-free Agent CLI tasks therefore survive legacy-artifact cleanup.
    /// </summary>
    public static bool UsesWscript(string taskName)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(
                "schtasks.exe",
                $"/Query /TN \"{taskName}\" /XML")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process is null)
                return false;

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            var output = (stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult())
                .Replace("\0", string.Empty);
            return process.ExitCode == 0
                && (output.Contains("wscript.exe", StringComparison.OrdinalIgnoreCase)
                    || output.Contains(".vbs", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    public static bool Run(string taskName) =>
        RunProcess("schtasks.exe", $"/Run /TN \"{taskName}\"") == 0;

    public static bool Enable(string taskName) =>
        RunProcess("schtasks.exe", $"/Change /TN \"{taskName}\" /ENABLE") == 0;

    public static bool Delete(string taskName) =>
        RunProcess("schtasks.exe", $"/Delete /F /TN \"{taskName}\"") == 0;

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
            return "PT0S";
        return $"PT{(int)duration.TotalHours}H{duration.Minutes}M{duration.Seconds}S";
    }

    private static int RunProcess(string fileName, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process is null)
                return -1;

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(20000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return -1;
            }

            try { Task.WaitAll(new[] { stdout, stderr }, 1000); } catch { }
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }
}
