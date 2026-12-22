using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Windows;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Runs a real LEO ACCESS Host agent in an isolated per-user root on this PC, enrols it through a
/// normal one-use invitation and exposes it as the Settings test computer. The agent is downloaded
/// from the configured backend the first time, then reused. Everything (screen capture, WebRTC,
/// input, camera, audio, keylog, cursor) is the same production path as a real remote Host.
/// </summary>
public sealed class LoopbackTestHostManager : IAsyncDisposable
{
    private readonly SessionClient _session;
    private readonly Func<string>? _emergencyShortcutProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _root;
    private readonly string _payloadDir;
    private readonly string _agentRoot;
    private readonly string _versionStampPath;
    private Process? _agent;
    private Guid? _deviceId;
    private long _lastAgentBytes;

    public LoopbackTestHostManager(SessionClient session, Func<string>? emergencyShortcutProvider = null)
    {
        _session = session;
        _emergencyShortcutProvider = emergencyShortcutProvider;
        _root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LeoAccess",
            "TestHost");
        _payloadDir = Path.Combine(_root, "payload");
        _agentRoot = Path.Combine(_root, "agent");
        _versionStampPath = Path.Combine(_root, "test-host-agent.version");
    }

    public event Action<string>? StatusChanged;

    public string TestComputerName =>
        !string.IsNullOrWhiteSpace(_session.SignedInUsername)
            ? AccountIdentity.DisplayUsername(_session.SignedInUsername)
            : Environment.MachineName.ToUpperInvariant();
    public long LastAgentBytes => Interlocked.Read(ref _lastAgentBytes);
    public bool IsAgentRunning => _agent is { HasExited: false };

    public bool IsPrepared
    {
        get
        {
            var exe = Path.Combine(_payloadDir, "LeoAccess.Host.Agent.exe");
            var configPath = Path.Combine(_agentRoot, "agent-config.json");
            return File.Exists(exe) && TryReadDeviceId(configPath) is not null;
        }
    }

    public async Task<DeviceDto?> EnsureReadyAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Status("Checking the test computer…");

            if (IsAgentRunning && _deviceId is Guid runningId)
            {
                var runningDevice = await FindDeviceAsync(runningId, ct);
                if (runningDevice is { } running && IsOnline(running))
                    return running;
            }

            var exe = Path.Combine(_payloadDir, "LeoAccess.Host.Agent.exe");
            var configPath = Path.Combine(_agentRoot, "agent-config.json");

            // Allow an explicit local agent binary (for isolated verification) or a colocated
            // build alongside the Controller to be used without needing a production VPS deployment.
            var localOverrideExe = ResolveLocalAgentOverride();
            if (!string.IsNullOrWhiteSpace(localOverrideExe))
            {
                exe = localOverrideExe;
            }
            else
            {
                var remoteManifest = await _session.GetHostAgentManifestAsync(ct);
                var remoteSha = remoteManifest?.Sha256;

                if (Directory.Exists(_payloadDir)
                    && File.Exists(exe)
                    && remoteSha is { Length: 64 }
                    && !PayloadStampMatches(remoteSha))
                {
                    Status("Refreshing the test host agent to match the backend Host package…");
                    await StopAgentAsync();
                    TryDeleteDirectory(_payloadDir);
                    try { File.Delete(_versionStampPath); } catch { }
                }
            }

            if (File.Exists(exe) && TryReadDeviceId(configPath) is Guid existingDeviceId)
            {
                _deviceId = existingDeviceId;
                Status($"Starting existing test host agent for {TestComputerName}…");
                await StopAgentAsync();
                StartAgent(exe, _session.BackendBaseUrl, enrolmentToken: null);
                var existing = await WaitForDeviceAsync(existingDeviceId, ct);
                if (existing is not null)
                {
                    await WaitForAgentHubReadyAsync(ct);
                    return await RenameTestHostAsync(existing, ct);
                }

                Status("Existing test host did not reconnect; creating a fresh test enrolment…");
                await StopAgentAsync();
            }

            if (string.IsNullOrWhiteSpace(_session.BackendBaseUrl))
                throw new InvalidOperationException("Sign in before starting the test computer.");

            Status("Creating a one-use test host invitation…");
            var invitation = await _session.CreateOneLinkInvitationAsync(
                new CreateInvitationRequestDto(
                    TargetDeviceName: TestComputerName,
                    ExpiresInMinutes: 120,
                    AutoApprove: true,
                    EnableUnattended: true,
                    GrantedPermissions: DevicePermissionBundles.FullStealth,
                    DocumentFormat: InvitationDocumentFormat.None),
                ct);

            if (string.IsNullOrWhiteSpace(localOverrideExe))
            {
                Directory.CreateDirectory(_root);
                var zipPath = Path.Combine(_root, "LeoAccess.Host.Agent.zip");
                Status("Downloading the current Host agent (about 70 MB, first use only)…");
                var bytes = await DownloadAgentAsync(invitation.RawToken, zipPath, ct);
                Interlocked.Exchange(ref _lastAgentBytes, bytes);
                Status($"Downloaded {bytes:N0} bytes. Extracting the test Host agent…");

                TryDeleteDirectory(_payloadDir);
                var zipHash = ComputeFileSha256(zipPath);
                ZipFile.ExtractToDirectory(zipPath, _payloadDir, overwriteFiles: true);
                try { File.Delete(zipPath); } catch { }
                try { File.WriteAllText(_versionStampPath, zipHash); } catch { }

                exe = Path.Combine(_payloadDir, "LeoAccess.Host.Agent.exe");
                if (!File.Exists(exe))
                    throw new FileNotFoundException("The downloaded Host package did not contain LeoAccess.Host.Agent.exe.", exe);
            }

            Status("Starting and enrolling the test Host agent…");
            StartAgent(exe, _session.BackendBaseUrl, invitation.RawToken);
            var deviceId = await WaitForConfigAsync(configPath, ct);
            _deviceId = deviceId;
            var device = await WaitForDeviceAsync(deviceId, ct);
            if (device is null)
                throw new InvalidOperationException("The test Host enrolled but did not become online within the timeout.");

            await WaitForAgentHubReadyAsync(ct);
            return await RenameTestHostAsync(device, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> GetStatusAsync()
    {
        if (IsAgentRunning)
        {
            if (_deviceId is Guid id)
            {
                var device = await FindDeviceAsync(id, CancellationToken.None);
                if (device is { } d && IsOnline(d))
                    return $"Test host running: {d.DisplayName}. Connect opens the normal Remote Screen.";
            }
            return "Test host agent is running and connecting…";
        }

        var exe = Path.Combine(_payloadDir, "LeoAccess.Host.Agent.exe");
        var configPath = Path.Combine(_agentRoot, "agent-config.json");
        if (File.Exists(exe) && TryReadDeviceId(configPath) is not null)
            return $"Test host ready: {TestComputerName}. Click Connect to start it and open the normal Remote Screen.";

        return "Test host not prepared. The first Connect downloads the current Host agent (about 70 MB) once.";
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopAgentAsync();
            Status("Test host stopped.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private bool PayloadStampMatches(string remoteSha256)
    {
        try
        {
            return File.Exists(_versionStampPath)
                && string.Equals(
                    File.ReadAllText(_versionStampPath).Trim(),
                    remoteSha256.Trim(),
                    StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveLocalAgentOverride()
    {
        var configured = Environment.GetEnvironmentVariable("LEOACCESS_TEST_HOST_AGENT_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured.Trim()))
            return Path.GetFullPath(configured.Trim());

        var sibling = Path.Combine(AppContext.BaseDirectory, "HostAgent", "LeoAccess.Host.Agent.exe");
        if (File.Exists(sibling))
            return sibling;

        return null;
    }

    private void StartAgent(string exe, string? serverUrl, string? enrolmentToken)
    {
        if (IsAgentRunning)
            return;

        var emergencyShortcut = _emergencyShortcutProvider?.Invoke();
        if (string.IsNullOrWhiteSpace(emergencyShortcut) || !ControlShortcutParser.TryParse(emergencyShortcut, out _))
            emergencyShortcut = ControlShortcutParser.DefaultControlShortcut;

        var startInfo = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? _payloadDir
        };
        startInfo.Environment["LEOACCESS_AGENT_ROOT"] = _agentRoot;
        startInfo.Environment["LEOACCESS_AGENT_INSTANCE"] = "TestHost";
        startInfo.Environment["LEOACCESS_LOOPBACK_CONTROLLER_PID"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        startInfo.Environment["LEOACCESS_EMERGENCY_SHORTCUT"] = emergencyShortcut;

        if (!string.IsNullOrWhiteSpace(serverUrl))
        {
            startInfo.ArgumentList.Add("--server");
            startInfo.ArgumentList.Add(serverUrl.TrimEnd('/'));
        }
        if (!string.IsNullOrWhiteSpace(enrolmentToken))
        {
            startInfo.ArgumentList.Add("--enrol");
            startInfo.ArgumentList.Add(enrolmentToken.Trim());
        }

        _agent = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the test Host agent process.");
    }

    private async Task StopAgentAsync()
    {
        // Immediately trigger local emergency release so any active Exclusive Control hooks are
        // unhooked cleanly before stopping or terminating the test Host agent process.
        EmergencyReleaseSignal.Trigger();

        var agent = _agent;
        _agent = null;
        if (agent is not null)
        {
            try
            {
                if (!agent.HasExited)
                {
                    agent.Kill(entireProcessTree: true);
                    agent.WaitForExit(5000);
                }
            }
            catch
            {
                // Best effort.
            }
            finally
            {
                agent.Dispose();
            }
        }

        // A previous Controller instance may have started the test Host agent. Its process still
        // holds the payload EXE open, so a version refresh must terminate it before deleting files.
        foreach (var process in Process.GetProcessesByName("LeoAccess.Host.Agent"))
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(path)
                    || !path.StartsWith(_payloadDir, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
            }
            catch
            {
                // Best effort; the payload may already be gone.
            }
            finally
            {
                process.Dispose();
            }
        }

        await Task.CompletedTask;
    }

    private static void TryDeleteDirectory(string path)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!Directory.Exists(path))
                    return;
                Directory.Delete(path, recursive: true);
                return;
            }
            catch when (attempt < 3)
            {
                Thread.Sleep(400);
            }
        }
    }

    private async Task<long> DownloadAgentAsync(string rawToken, string destination, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        var url = $"{_session.BackendBaseUrl.TrimEnd('/')}/install/{Uri.EscapeDataString(rawToken)}";
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var totalBytes = response.Content.Headers.ContentLength ?? 0;
        long downloadedBytes = 0;
        var lastPercent = -1;
        await using (var output = File.Create(destination))
        await using (var input = await response.Content.ReadAsStreamAsync(ct))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                downloadedBytes += read;
                if (totalBytes > 0)
                {
                    var percent = (int)Math.Clamp(downloadedBytes * 100L / totalBytes, 0, 100);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        Status($"Downloading the test Host agent: {downloadedBytes / (1024d * 1024d):0.0} MB / {totalBytes / (1024d * 1024d):0.0} MB ({percent}%).");
                    }
                }
                else
                {
                    Status($"Downloading the test Host agent: {downloadedBytes / (1024d * 1024d):0.0} MB.");
                }
            }
        }

        var length = new FileInfo(destination).Length;
        if (length < 1_000_000)
            throw new InvalidOperationException($"The downloaded Host package is unexpectedly small ({length} bytes).");
        return length;
    }

    private async Task<Guid> WaitForConfigAsync(string configPath, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (TryReadDeviceId(configPath) is Guid id)
                return id;
            await Task.Delay(350, ct);
        }
        throw new TimeoutException("The test Host agent did not write its enrolment configuration within 45 seconds.");
    }

    private static async Task WaitForAgentHubReadyAsync(CancellationToken ct)
    {
        // The agent can report REST "online" a moment before its SignalR connection is registered in
        // the tracker. Starting a session in that window loses the SessionAuthorised grant because the
        // backend sends it to the device's active control-plane connection. A short settle avoids the
        // race without adding delay to normal remote-Host connections.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
    }

    private async Task<DeviceDto?> WaitForDeviceAsync(Guid deviceId, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var device = await FindDeviceAsync(deviceId, ct);
            if (device is not null && IsOnline(device))
                return device;
            await Task.Delay(500, ct);
        }
        return null;
    }

    private async Task<DeviceDto?> FindDeviceAsync(Guid deviceId, CancellationToken ct)
    {
        try
        {
            var devices = await _session.GetAuthorisedDevicesAsync(ct);
            return devices.FirstOrDefault(d => d.Id == deviceId);
        }
        catch
        {
            return null;
        }
    }

    private async Task<DeviceDto> RenameTestHostAsync(DeviceDto device, CancellationToken ct)
    {
        if (string.Equals(device.DisplayName, TestComputerName, StringComparison.Ordinal))
            return device;

        try
        {
            return await _session.RenameDeviceAsync(device.Id, TestComputerName, ct);
        }
        catch
        {
            // Renaming is a convenience; the test session still works with the machine name.
            return device;
        }
    }

    private static Guid? TryReadDeviceId(string configPath)
    {
        try
        {
            if (!File.Exists(configPath))
                return null;
            using var document = JsonDocument.Parse(File.ReadAllText(configPath));
            if (document.RootElement.TryGetProperty("deviceId", out var value)
                && Guid.TryParse(value.GetString(), out var id))
            {
                return id;
            }
        }
        catch
        {
            // Agent may be mid-write; retry on the next poll.
        }
        return null;
    }

    private static bool IsOnline(DeviceDto device) =>
        device.Status is DeviceStatus.Online or DeviceStatus.InSession;

    private void Status(string message) => StatusChanged?.Invoke(message);

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
