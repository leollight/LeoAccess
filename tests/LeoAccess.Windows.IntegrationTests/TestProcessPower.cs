using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LeoAccess.Windows.IntegrationTests;

/// <summary>
/// The integration suite runs real capture, WebRTC, and low-level input hooks against the
/// interactive desktop. If Windows turns the display off or locks the workstation during the
/// four-minute run, BitBlt returns ERROR_NOT_ENOUGH_MEMORY, frame production stops, and
/// WH_KEYBOARD_LL installation fails - producing failures that never reproduce in a short
/// isolated run. Keep the display and system awake for the lifetime of the test process.
/// </summary>
internal static class TestProcessPower
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    [ModuleInitializer]
    internal static void Initialize()
    {
        if (!OperatingSystem.IsWindows())
            return;

        SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired);
        AppDomain.CurrentDomain.ProcessExit += static (_, _) => SetThreadExecutionState(EsContinuous);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);
}
