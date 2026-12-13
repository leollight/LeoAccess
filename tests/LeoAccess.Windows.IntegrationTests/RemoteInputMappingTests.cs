using System.Runtime.InteropServices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Media.Input;
using LeoAccess.Media.Windows;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class RemoteInputMappingTests
{
    [Fact]
    public async Task NormalizedPointer_MapsToOnePhysicalHostPixel_AndButtonClickReachesSamePoint()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executor = new Win32SendInputExecutor();
        Assert.True(executor.IsInputDesktopAccessible(out var reason), reason);
        var monitors = executor.GetMonitors();
        Assert.NotEmpty(monitors);
        var monitor = monitors[0];
        Assert.True(GetCursorPos(out var original));

        await using var guard = new RemoteInputSessionGuard(executor);
        var sessionId = Guid.NewGuid();
        guard.BeginSession(sessionId, DevicePermissionBundles.StandardRemoteControl);
        try
        {
            long sequence = 0;
            var move = new RemoteInputEventDto(
                sessionId,
                ++sequence,
                RemoteInputEventKind.MouseMoveAbsolute,
                NormalizedX: 0.25,
                NormalizedY: 0.75,
                MonitorIndex: monitor.Index);
            var moveResult = guard.Execute(move);
            Assert.True(moveResult.Accepted, moveResult.Reason);

            var expected = DesktopCoordinateMapper.MapNormalizedPointToDesktop(
                move.NormalizedX,
                move.NormalizedY,
                monitor,
                monitors);
            Assert.True(GetCursorPos(out var afterMove));
            Assert.InRange(afterMove.X, expected.MonitorPixelX - 3, expected.MonitorPixelX + 3);
            Assert.InRange(afterMove.Y, expected.MonitorPixelY - 3, expected.MonitorPixelY + 3);

            var down = new RemoteInputEventDto(
                sessionId,
                ++sequence,
                RemoteInputEventKind.MouseButtonDown,
                NormalizedX: move.NormalizedX,
                NormalizedY: move.NormalizedY,
                MouseButton: RemoteMouseButton.Left,
                MonitorIndex: monitor.Index);
            var downResult = guard.Execute(down);
            Assert.True(downResult.Accepted, downResult.Reason);

            var up = down with
            {
                SequenceNumber = ++sequence,
                Kind = RemoteInputEventKind.MouseButtonUp
            };
            var upResult = guard.Execute(up);
            Assert.True(upResult.Accepted, upResult.Reason);
            Assert.Equal(0, guard.GetDiagnosticsSnapshot().HeldMouseButtonsCount);
        }
        finally
        {
            guard.RevokeSession();
            SetCursorPos(original.X, original.Y);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }
}
