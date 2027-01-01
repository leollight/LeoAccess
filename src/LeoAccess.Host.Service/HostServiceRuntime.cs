using System.Diagnostics;
using System.IO.Pipes;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Media;
using LeoAccess.Media.Audio;
using LeoAccess.Security;
using LeoAccess.Windows;

namespace LeoAccess.Host.Service;

public enum HostServiceRuntimeState
{
    Created = 0,
    Starting = 1,
    Running = 2,
    DegradedBackend = 3,
    Revoked = 4,
    Stopping = 5,
    Stopped = 6,
    Faulted = 7
}

public sealed class HostWorkerOptions
{
    public string PipeName { get; set; } = NamedPipeSecurityHelper.DefaultAgentPipeName;
    public string? IpcSecretFilePathOverride { get; set; }
    public bool ApplyRestrictedIpcFileAcl { get; set; } = true;
    public bool EnableBackendLoop { get; set; } = true;
    public bool EnablePipeServerLoop { get; set; } = true;
    public bool EnableConsoleAgentSupervision { get; set; } = true;
    public bool RequireStrictAgentBinaryVerification { get; set; } = true;
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan PipeMessageReadTimeout { get; set; } = TimeSpan.FromSeconds(45);
    public TimeSpan PipeWriteTimeout { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan ShutdownStatusTimeout { get; set; } = TimeSpan.FromSeconds(3);
    public TimeSpan BackendPollInterval { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan AgentSupervisorPollInterval { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan AgentInitialLaunchBackoff { get; set; } = TimeSpan.FromSeconds(3);
    public TimeSpan AgentMaxLaunchBackoff { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>
    /// If the Agent process exists but does not establish its authenticated IPC connection
    /// within this window, the service terminates it and launches a fresh Agent. This
    /// recovers a hung/partially-started process without requiring a manual restart.
    /// </summary>
    public TimeSpan AgentIpcRecoveryTimeout { get; set; } = TimeSpan.FromSeconds(75);
    public TimeSpan AuthFailureInitialBackoff { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan AuthFailureMaxBackoff { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan[]? HubReconnectDelays { get; set; }
    public Func<CancellationToken, Task>? CustomWorkerLoopOverride { get; set; }
    public bool EnableWebRtcHostPipeline { get; set; } = true;
    public CaptureManager? WebRtcCaptureManagerOverride { get; set; }
    // Managed VP8 default balances CPU headroom and smooth frame rates across remote desktops until adaptive profiling in Stage 2B.5.
    public MediaQualityConfigDto WebRtcQualityConfig { get; set; } = new(MaxWidth: 1280, MaxHeight: 720, MinFps: 5, TargetFps: 15, MinBitrateKbps: 500, MaxBitrateKbps: 3000);
    public CaptureOptions WebRtcCaptureOptions { get; set; } = new();
    public bool EnableWebRtcAudio { get; set; } = OperatingSystem.IsWindows();
    public Func<IAudioCaptureSource>? WebRtcAudioCaptureSourceFactory { get; set; }
    public Func<IAudioPlaybackSink>? WebRtcAudioPlaybackSinkFactory { get; set; }
}

public interface IHostSessionSupervisor
{
    uint GetActiveConsoleSessionId();
    bool IsAgentRunningInSession(uint sessionId);
    bool TerminateAgentInSession(uint sessionId);
    bool TryLaunchAgentInSession(uint sessionId, string agentExecutablePath, out string diagnosticMessage);
}

public interface IHostPipeClientVerifier
{
    bool VerifyConnectedAgentProcess(
        NamedPipeServerStream pipe,
        string? expectedExecutablePath,
        bool requireExecutableMatch,
        out uint clientPid,
        out uint clientSessionId,
        out string actualExecutablePath,
        out string failureReason);
}

public sealed class WindowsSessionAgentSupervisor : IHostSessionSupervisor
{
    public uint GetActiveConsoleSessionId() =>
        OperatingSystem.IsWindows() ? NamedPipeSecurityHelper.GetActiveConsoleSessionId() : 0;

    public bool IsAgentRunningInSession(uint sessionId)
    {
        if (sessionId is 0 or 0xFFFFFFFF)
            return false;

        foreach (var procName in new[] { "LeoAccess.Host.Agent", "Microsoft Zaccess" })
        {
            foreach (var proc in Process.GetProcessesByName(procName))
            {
                try
                {
                    if ((uint)proc.SessionId == sessionId)
                        return true;
                }
                catch
                {
                    // Process may have exited during enumeration.
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }

        return false;
    }

    public bool TerminateAgentInSession(uint sessionId)
    {
        if (!OperatingSystem.IsWindows() || sessionId is 0 or 0xFFFFFFFF)
            return false;

        var terminated = false;
        foreach (var procName in new[] { "LeoAccess.Host.Agent", "Microsoft Zaccess" })
        {
            foreach (var proc in Process.GetProcessesByName(procName))
            {
                try
                {
                    if ((uint)proc.SessionId != sessionId)
                        continue;
                    proc.Kill(entireProcessTree: true);
                    terminated = true;
                }
                catch
                {
                    // A process exiting on its own is fine; the launcher retries next tick.
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }

        return terminated;
    }

    public bool TryLaunchAgentInSession(uint sessionId, string agentExecutablePath, out string diagnosticMessage)
    {
        if (!OperatingSystem.IsWindows())
        {
            diagnosticMessage = "Windows session launch skipped on non-Windows host.";
            return false;
        }

        return InteractiveSessionLauncher.TryLaunchAgentInActiveConsoleSession(agentExecutablePath, out diagnosticMessage);
    }
}

public sealed class WindowsPipeClientVerifier : IHostPipeClientVerifier
{
    public bool VerifyConnectedAgentProcess(
        NamedPipeServerStream pipe,
        string? expectedExecutablePath,
        bool requireExecutableMatch,
        out uint clientPid,
        out uint clientSessionId,
        out string actualExecutablePath,
        out string failureReason)
    {
        if (!OperatingSystem.IsWindows())
        {
            clientPid = 0;
            clientSessionId = 0;
            actualExecutablePath = string.Empty;
            failureReason = "Named-pipe process verification requires Windows.";
            return false;
        }

        return NamedPipeSecurityHelper.VerifyConnectedAgentProcess(
            pipe,
            expectedExecutablePath,
            requireExecutableMatch,
            out clientPid,
            out clientSessionId,
            out actualExecutablePath,
            out failureReason);
    }
}
