using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LeoAccess.Media.Windows;

/// <summary>Shared lock state so capture providers only start the Winlogon helper when needed.</summary>
public static class LockScreenCaptureState
{
    public static volatile bool IsLocked;

    private static readonly object SecurePromptSync = new();
    private static DateTimeOffset _securePromptCheckedAt = DateTimeOffset.MinValue;
    private static bool _securePromptPresent;

    /// <summary>
    /// True while a UAC consent prompt (consent.exe) is running in this session. UAC uses
    /// the secure Winlogon desktop even though the session is otherwise unlocked, so DXGI
    /// and WGC cannot capture it and the Controller must receive the secure-desktop feed.
    /// </summary>
    public static bool IsSecurePromptPresent
    {
        get
        {
            if (!OperatingSystem.IsWindows())
                return false;

            lock (SecurePromptSync)
            {
                var now = DateTimeOffset.UtcNow;
                if (now - _securePromptCheckedAt < TimeSpan.FromSeconds(1))
                    return _securePromptPresent;

                _securePromptCheckedAt = now;
                try
                {
                    var sessionId = Process.GetCurrentProcess().SessionId;
                    _securePromptPresent = ProcessRunningInSession("consent", sessionId);
                }
                catch
                {
                    _securePromptPresent = false;
                }
                return _securePromptPresent;
            }
        }
    }

    /// <summary>True while the secure lock or UAC desktop should own the capture feed.</summary>
    public static bool IsLockDesktopActive =>
        OperatingSystem.IsWindows()
        && (IsLocked || IsSecurePromptPresent || LockScreenPrintCaptureProvider.IsLockWindowPresent());

    private static bool ProcessRunningInSession(string processName, int sessionId)
    {
        foreach (var process in Process.GetProcessesByName(processName))
        {
            try
            {
                if (process.SessionId == sessionId)
                    return true;
            }
            catch
            {
                // Process may exit during enumeration.
            }
            finally
            {
                process.Dispose();
            }
        }

        return false;
    }
}

/// <summary>
/// Reads lock-screen frames produced by a small Agent helper process created on
/// winsta0\Winlogon. The helper captures the real secure/lock desktop with GDI and writes
/// raw BGRA frames; the normal Agent process cannot see that desktop with DXGI/WGC.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WinlogonFrameFileCaptureProvider : IScreenCapture
{
    private readonly string _framePath = Path.Combine(
        Path.GetTempPath(), $"leo-winlogon-frame-{Guid.NewGuid():N}.bin");
    private Process? _helper;
    private long _frames;
    private int _width;
    private int _height;
    private readonly byte[]?[] _frameBuffers = new byte[]?[2];
    private int _frameBufferIndex;
    private string _status = "Idle";
    private string? _lastError;

    public string ProviderName => "WinlogonFrameFile";
    public bool SupportsDisplayAffinityExclusion => true;
    public bool IsSupported() => LockScreenCaptureState.IsLockDesktopActive;

    public IReadOnlyList<MonitorInfo> EnumerateMonitors() => Win32MonitorEnumerator.EnumerateMonitors();

    public Task InitializeAsync(int monitorIndex, CancellationToken cancellationToken) =>
        InitializeAsync(new CaptureOptions(monitorIndex), cancellationToken);

    public Task InitializeAsync(CaptureOptions options, CancellationToken cancellationToken)
    {
        if (!IsSupported())
            throw new PlatformNotSupportedException("Windows is not locked; Winlogon capture is idle.");

        CleanupStaleFrameFiles();
        try { File.Delete(_framePath); } catch { }
        var helperPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(helperPath))
            throw new PlatformNotSupportedException("The Agent executable path is unavailable for Winlogon capture.");

        var commandLine = $"\"{helperPath}\" --lock-capture \"{_framePath}\"";
        var startup = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            lpDesktop = "winsta0\\Winlogon",
            wShowWindow = 0
        };

        var startedLocally = CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
            0x08000000, IntPtr.Zero, null, ref startup, out var processInfo);
        if (startedLocally)
        {
            try { CloseHandle(processInfo.hThread); } catch { }
            try
            {
                _helper = Process.GetProcessById(processInfo.dwProcessId);
            }
            catch
            {
                // Fall through to the common close below.
            }
            try { CloseHandle(processInfo.hProcess); } catch { }
        }
        else
        {
            startedLocally = TryStartServiceCapture(_framePath);
        }

        if (!startedLocally)
            throw new PlatformNotSupportedException(
                $"Could not start the Winlogon capture helper (Win32 {Marshal.GetLastWin32Error()}).");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(6);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryReadHeader())
            {
                _status = "Capturing Winlogon desktop";
                return Task.CompletedTask;
            }
            Thread.Sleep(100);
        }

        DisposeHelper();
        throw new PlatformNotSupportedException("The Winlogon capture helper did not produce a frame.");
    }

    public Task<VideoFrame?> CaptureNextFrameAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!LockScreenCaptureState.IsLockDesktopActive)
            throw new CaptureSessionUnavailableException("Windows unlocked; the Winlogon capture feed ended.");

        try
        {
            using var stream = new FileStream(_framePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[8];
            if (stream.Read(header) != 8)
                return Task.FromResult<VideoFrame?>(null);
            var width = BitConverter.ToInt32(header[..4]);
            var height = BitConverter.ToInt32(header[4..]);
            if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
                return Task.FromResult<VideoFrame?>(null);
            var length = width * height * 4;
            var bufferIndex = _frameBufferIndex ^ 1;
            _frameBufferIndex = bufferIndex;
            var buffer = _frameBuffers[bufferIndex];
            if (buffer is null || buffer.Length != length)
            {
                buffer = new byte[length];
                _frameBuffers[bufferIndex] = buffer;
            }

            var read = 0;
            while (read < length)
            {
                var n = stream.Read(buffer, read, length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read != length)
                return Task.FromResult<VideoFrame?>(null);

            _width = width;
            _height = height;
            Interlocked.Increment(ref _frames);
            _status = "Capturing Winlogon desktop";
            _lastError = null;
            return Task.FromResult<VideoFrame?>(new VideoFrame(
                width, height, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                buffer, Stride: width * 4, MonitorIndex: 0));
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            throw new CaptureSessionUnavailableException("Winlogon frame read failed: " + ex.Message, ex);
        }
    }

    private static void CleanupStaleFrameFiles()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var path in Directory.EnumerateFiles(
                         Path.GetTempPath(),
                         "leo-winlogon-frame-*.bin",
                         SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff)
                        File.Delete(path);
                }
                catch
                {
                    // Another provider may still own the file.
                }
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    public CaptureDiagnostics GetDiagnostics() => new(
        ProviderName, 0, _width, _height, Interlocked.Read(ref _frames), 5,
        _status, _lastError, _lastError is not null);

    private bool TryReadHeader()
    {
        try
        {
            using var stream = new FileStream(_framePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < 8) return false;
            Span<byte> header = stackalloc byte[8];
            if (stream.Read(header) != 8) return false;
            var w = BitConverter.ToInt32(header[..4]);
            var h = BitConverter.ToInt32(header[4..]);
            return w > 0 && h > 0 && w <= 16384 && h <= 16384;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryStartServiceCapture(string framePath)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", "LeoAccess.SecureDesktop", PipeDirection.InOut);
            pipe.Connect(1500);
            using var writer = new StreamWriter(pipe, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, System.Text.Encoding.UTF8, leaveOpen: true);
            // The UAC consent UI always lives on the secure Winlogon desktop. A normal
            // user process cannot resolve that desktop name, so select it explicitly.
            var activeDesktop = Win32MonitorEnumerator.GetInputDesktopName();
            var desktopName = LockScreenCaptureState.IsSecurePromptPresent
                ? "Winlogon"
                : string.IsNullOrWhiteSpace(activeDesktop) ? "Default" : activeDesktop;
            writer.WriteLine(
                "CAPTURE " + Process.GetCurrentProcess().SessionId + " " + desktopName + " "
                + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(framePath)));
            var line = reader.ReadLine();
            return line is not null && line.StartsWith("OK", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void DisposeHelper()
    {
        try { _helper?.Kill(entireProcessTree: true); } catch { }
        try { _helper?.Dispose(); } catch { }
        _helper = null;
        try { File.Delete(_framePath); } catch { }
    }

    public ValueTask DisposeAsync()
    {
        DisposeHelper();
        _status = "Disposed";
        return ValueTask.CompletedTask;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(
        string? applicationName, string commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory,
        ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
