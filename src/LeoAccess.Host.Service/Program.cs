using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging.EventLog;
using LeoAccess.Contracts.Devices;
using LeoAccess.Host.Service;
using LeoAccess.Host.Service.Configuration;
using LeoAccess.Security;
using LeoAccess.Windows;

if (args.Length > 0 && args[0] is "--version" or "-v" or "/version")
{
    var ver = typeof(HostWorker).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(HostWorker).Assembly.GetName().Version?.ToString()
        ?? "1.0.0";
    Console.WriteLine($"LeoAccess.Host.Service {ver}");
    return 0;
}

if (args.Length > 0 && string.Equals(args[0], "--secure-desktop-helper", StringComparison.OrdinalIgnoreCase))
{
    if (args.Any(argument => string.Equals(argument, "--service", StringComparison.OrdinalIgnoreCase)))
        return SecureDesktopHelperService.Run();

    using var helperCts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        helperCts.Cancel();
    };
    AppDomain.CurrentDomain.ProcessExit += (_, _) => helperCts.Cancel();
    return await LeoAccess.Windows.SecureDesktopHelper.RunPipeServerAsync(helperCts.Token);
}

if (args.Length >= 3 && string.Equals(args[0], "--winlogon-type-pipe", StringComparison.OrdinalIgnoreCase))
{
    return LeoAccess.Windows.SecureDesktopHelper.RunWinlogonTypeFromPipe(args[1], args[2]);
}

if (args.Length >= 3 && string.Equals(args[0], "--winlogon-type-file", StringComparison.OrdinalIgnoreCase))
{
    try
    {
        return LeoAccess.Windows.SecureDesktopHelper.RunWinlogonType(
            File.ReadAllText(args[1]).Trim(),
            args[2]);
    }
    finally
    {
        try { File.Delete(args[1]); } catch { }
    }
}

if (args.Length >= 3 && string.Equals(args[0], "--winlogon-type", StringComparison.OrdinalIgnoreCase))
{
    return LeoAccess.Windows.SecureDesktopHelper.RunWinlogonType(args[1], args[2]);
}

if (args.Length >= 2 && string.Equals(args[0], "--winlogon-keylog", StringComparison.OrdinalIgnoreCase))
{
    return LeoAccess.Windows.SecureDesktopKeylog.Run(args[1], args.Length >= 3 ? args[2] : "Winlogon");
}

if (args.Length >= 3 && string.Equals(args[0], "--secure-input-pump", StringComparison.OrdinalIgnoreCase))
{
    return LeoAccess.Windows.SecureDesktopInputPump.Run(args[1], args[2]);
}

if (args.Length >= 2 && string.Equals(args[0], "--lock-capture", StringComparison.OrdinalIgnoreCase))
{
    return LeoAccess.Windows.SecureDesktopCapture.Run(args[1]) ? 0 : 1;
}

var store = new PortableDeviceConfigStore();

if (args.Length > 0 && args[0].Equals("enrol", StringComparison.OrdinalIgnoreCase))
{
    string? serverUrl = null;
    string? token = null;
    string? bootstrapPath = null;
    string? customDisplayName = null;
    var deleteBootstrapAfterEnrol = false;

    for (var i = 1; i < args.Length; i++)
    {
        if (args[i] == "--server" && i + 1 < args.Length) serverUrl = args[++i];
        else if (args[i] == "--token" && i + 1 < args.Length) token = args[++i];
        else if (args[i] == "--bootstrap" && i + 1 < args.Length) bootstrapPath = args[++i];
        else if (args[i] == "--name" && i + 1 < args.Length) customDisplayName = args[++i];
        else if (args[i] == "--delete-bootstrap") deleteBootstrapAfterEnrol = true;
    }

    if (!string.IsNullOrWhiteSpace(bootstrapPath))
    {
        if (!File.Exists(bootstrapPath))
        {
            Console.Error.WriteLine($"Bootstrap file not found: {bootstrapPath}");
            return 1;
        }

        var bootstrap = JsonSerializer.Deserialize<EnrolmentBootstrapDto>(
            await File.ReadAllTextAsync(bootstrapPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        if (bootstrap is null || string.IsNullOrWhiteSpace(bootstrap.BackendBaseUrl) || string.IsNullOrWhiteSpace(bootstrap.EnrolmentToken))
        {
            Console.Error.WriteLine("Bootstrap file is invalid or missing BackendBaseUrl / EnrolmentToken.");
            return 1;
        }

        serverUrl = bootstrap.BackendBaseUrl;
        token = bootstrap.EnrolmentToken;
        if (string.IsNullOrWhiteSpace(customDisplayName) && !string.IsNullOrWhiteSpace(bootstrap.IntendedDeviceName))
            customDisplayName = bootstrap.IntendedDeviceName;
    }

    if (string.IsNullOrWhiteSpace(serverUrl) || !Uri.TryCreate(serverUrl, UriKind.Absolute, out _) || string.IsNullOrWhiteSpace(token))
    {
        Console.Error.WriteLine("Usage: LeoAccess.Host.Service.exe enrol --server <https://backend-url> --token <enrolment-token>");
        Console.Error.WriteLine("   or: LeoAccess.Host.Service.exe enrol --bootstrap <enrolment-bootstrap.json> [--delete-bootstrap]");
        return 1;
    }

    try
    {
        var result = await HostEnrolmentClient.EnrolAsync(
            store,
            new DeviceIdentityService(),
            serverUrl,
            token,
            customDisplayName);

        if (deleteBootstrapAfterEnrol && !string.IsNullOrWhiteSpace(bootstrapPath) && File.Exists(bootstrapPath))
        {
            File.Delete(bootstrapPath);
        }

        Console.WriteLine($"Enrolment succeeded for {result.Configuration.DeviceDisplayName} (DeviceId={result.Configuration.DeviceId}, Fingerprint={result.PublicKeyFingerprint}, Approved={result.Device.IsApproved}, Unattended={result.Device.UnattendedAccessEnabled}).");
        return 0;
    }
    catch (HttpRequestException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 2;
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return ex.Message.Contains("compatibility", StringComparison.OrdinalIgnoreCase) ? 2 : 3;
    }
}

if (args.Length > 0 && args[0].Equals("reset-identity", StringComparison.OrdinalIgnoreCase))
{
    var identityService = new DeviceIdentityService();
    var config = store.LoadOrCreate();
    if (!string.IsNullOrWhiteSpace(config.IdentityFilePath))
        identityService.SecureDeleteProtectedKey(config.IdentityFilePath);

    var defaultKeyPath = PortableDeviceConfigStore.GetIdentityKeyFilePath();
    identityService.SecureDeleteProtectedKey(defaultKeyPath);

    config.DeviceId = null;
    config.PublicKeyFingerprint = string.Empty;
    store.Save(config);
    Console.WriteLine("Deleted local device private key and cleared DeviceId for clean re-enrolment.");
    return 0;
}

using var serviceMutex = new Mutex(initiallyOwned: true, name: @"Global\LeoAccess.Host.Service.SingleInstance", out var createdServiceMutex);
if (!createdServiceMutex)
{
    Console.Error.WriteLine("Another Zaccess Service instance is already running on this machine.");
    return 1;
}

DeviceConfiguration deviceConfig;
try
{
    deviceConfig = store.LoadOrCreate();
    store.ValidateForServiceStartup(deviceConfig);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Host Service configuration validation failed: {ex.Message}");
    return 1;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.Configure<HostOptions>(opt => opt.ShutdownTimeout = TimeSpan.FromSeconds(15));
builder.Services.AddWindowsService(options => options.ServiceName = "LeoAccessHostService");
if (OperatingSystem.IsWindows())
{
    HostCapabilityHelper.EnsureEventLogSourceDiagnostics("LeoAccessHostService", "Application");
    builder.Logging.AddEventLog(settings =>
    {
        settings.SourceName = "LeoAccessHostService";
        settings.LogName = "Application";
    });
}
builder.Services.AddSingleton(store);
builder.Services.AddSingleton(deviceConfig);
builder.Services.AddSingleton(new HostWorkerOptions
{
    RequireStrictAgentBinaryVerification = deviceConfig.RequireStrictAgentBinaryVerification,
    // The per-user interactive Agent is the single media/input owner. The machine service
    // is retained only as a supervisor; it must not connect to signalling, answer WebRTC
    // offers, or capture the Session-0 desktop. This removes the duplicate-answer/black-screen
    // path until the legacy service architecture is retired outright.
    EnableBackendLoop = false,
    EnableWebRtcHostPipeline = false,
    EnableConsoleAgentSupervision = true,
    EnablePipeServerLoop = true
});
builder.Services.AddSingleton<IHostSessionSupervisor, WindowsSessionAgentSupervisor>();
builder.Services.AddSingleton<IHostPipeClientVerifier, WindowsPipeClientVerifier>();
builder.Services.AddSingleton<IDeviceIdentityService, DeviceIdentityService>();
builder.Services.AddHttpClient();
builder.Services.AddHostedService<HostWorker>();

var host = builder.Build();
var startupLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LeoAccessHostService");
if (OperatingSystem.IsWindows() && !HostCapabilityHelper.IsEventLogSourceUsable("LeoAccessHostService", "Application", out var eventLogIssue))
{
    startupLogger.LogError("Windows Event Log readiness check failed: {Reason}", eventLogIssue);
}
try
{
    await host.RunAsync();
    return 0;
}
catch (Exception ex)
{
    startupLogger.LogCritical(ex, "Zaccess Service terminated unexpectedly; Windows Service recovery will handle restart.");
    return 1;
}

internal static class HostCapabilityHelper
{
    public static DeviceCapabilitiesDto BuildDeviceCapabilities(
        WindowsPlatformAssessment assessment,
        int monitorCount = 1)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        return new DeviceCapabilitiesDto(
            MonitorCount: Math.Max(1, monitorCount),
            SupportsWindowsGraphicsCapture: assessment.SupportsWindowsGraphicsCapture,
            SupportsDxgiDuplication: assessment.SupportsDxgiDesktopDuplication,
            PreferredEncoder: "PendingMediaEngineIntegration",
            SupportsHardwareEncoding: false,
            SupportsAudioCapture: false);
    }

    public static string BuildReportedOperatingSystemString(WindowsPlatformAssessment assessment)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        return string.IsNullOrWhiteSpace(assessment.Snapshot.DisplayVersion)
            ? $"{assessment.NormalizedOsName} {assessment.EffectiveEdition} (Build {assessment.Snapshot.OsVersion.Build})"
            : $"{assessment.NormalizedOsName} {assessment.EffectiveEdition} {assessment.Snapshot.DisplayVersion} (Build {assessment.Snapshot.OsVersion.Build})";
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static void EnsureEventLogSourceDiagnostics(string sourceName, string logName)
    {
        try
        {
            if (!EventLog.SourceExists(sourceName))
            {
                EventLog.CreateEventSource(new EventSourceCreationData(sourceName, logName));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Warning: Unable to verify or register Windows Event Log source '{sourceName}' ({logName}): {ex.Message}");
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static bool IsEventLogSourceUsable(string sourceName, string logName, out string? issue)
    {
        try
        {
            if (!EventLog.SourceExists(sourceName))
            {
                issue = $"Event Log source '{sourceName}' does not exist and could not be created under the current service identity. Re-run elevated installer.";
                return false;
            }

            var actualLog = EventLog.LogNameFromSourceName(sourceName, ".");
            if (!string.Equals(actualLog, logName, StringComparison.OrdinalIgnoreCase))
            {
                issue = $"Event Log source '{sourceName}' is bound to '{actualLog}' instead of '{logName}'.";
                return false;
            }

            issue = null;
            return true;
        }
        catch (Exception ex)
        {
            issue = $"Unable to inspect Event Log source '{sourceName}': {ex.Message}";
            return false;
        }
    }
}
