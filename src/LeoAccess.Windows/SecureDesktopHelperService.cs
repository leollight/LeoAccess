using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LeoAccess.Windows;

/// <summary>
/// Minimal Service Control Manager host for the SYSTEM secure-desktop helper. The helper is a
/// pipe server with an infinite loop, so it needs the SCM dispatcher handshake; without it
/// `sc start LeoAccessSecureDesktop` fails with error 1053.
/// </summary>
[SupportedOSPlatform("windows")]
public static class SecureDesktopHelperService
{
    public const string ServiceName = "LeoAccessSecureDesktop";

    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceStartPending = 0x00000002;
    private const uint ServiceStopPending = 0x00000003;
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceAcceptStop = 0x00000001;
    private const uint ServiceControlStop = 0x00000001;

    private static CancellationTokenSource? _cts;
    private static IntPtr _statusHandle;

    private delegate void ServiceMainCallback(int argumentCount, IntPtr arguments);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        public string? ServiceName;
        public IntPtr ServiceProcedure;
    }

    private delegate int ServiceControlHandler(int control, int eventType, IntPtr eventData, IntPtr context);

    public static int Run()
    {
        var main = new ServiceMainCallback(ServiceMain);
        var table = new[]
        {
            new ServiceTableEntry
            {
                ServiceName = ServiceName,
                ServiceProcedure = Marshal.GetFunctionPointerForDelegate(main)
            },
            new ServiceTableEntry { ServiceName = null, ServiceProcedure = IntPtr.Zero }
        };

        if (!StartServiceCtrlDispatcher(table))
            return Marshal.GetLastWin32Error();

        GC.KeepAlive(main);
        return 0;
    }

    private static void ServiceMain(int argumentCount, IntPtr arguments)
    {
        var handler = new ServiceControlHandler(ControlHandler);
        _statusHandle = RegisterServiceCtrlHandlerEx(ServiceName, handler, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
            return;

        Report(ServiceStartPending, controlsAccepted: 0);
        _cts = new CancellationTokenSource();
        try
        {
            Report(ServiceRunning, ServiceAcceptStop);
            SecureDesktopHelper.RunPipeServerAsync(_cts.Token).GetAwaiter().GetResult();
        }
        catch
        {
            // The SCM state below still reports a clean stop; detailed errors are on stderr.
        }
        finally
        {
            Report(ServiceStopped, controlsAccepted: 0);
            _cts.Dispose();
            _cts = null;
        }

        GC.KeepAlive(handler);
    }

    private static int ControlHandler(int control, int eventType, IntPtr eventData, IntPtr context)
    {
        if (control == ServiceControlStop)
        {
            Report(ServiceStopPending, controlsAccepted: 0);
            try { _cts?.Cancel(); } catch { }
        }

        return 0;
    }

    private static void Report(uint state, uint controlsAccepted)
    {
        var handle = _statusHandle;
        if (handle == IntPtr.Zero)
            return;

        var status = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = controlsAccepted,
            Win32ExitCode = 0,
            ServiceSpecificExitCode = 0,
            CheckPoint = 0,
            WaitHint = state is ServiceStartPending or ServiceStopPending ? 5000u : 0u
        };
        SetServiceStatus(handle, ref status);
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartServiceCtrlDispatcher(ServiceTableEntry[] serviceTable);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(
        string serviceName,
        ServiceControlHandler handler,
        IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr statusHandle, ref ServiceStatus status);
}
