using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace LeoAccess.Windows;

/// <summary>
/// Lightweight bidirectional text-clipboard bridge for an active remote session.
/// It operates on the real Windows clipboard, so copied text can be pasted into
/// any local application (and remote text can be pasted back on the Host) without
/// depending on the Controller window being focused.
/// </summary>
public sealed class ClipboardSyncService : IDisposable
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private const int MaxTextLength = 262_144;
    private readonly Func<string, Task> _sendAsync;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;
    private readonly object _sync = new();
    private string _lastText = string.Empty;
    private int _started;
    private int _disposed;

    public ClipboardSyncService(Func<string, Task> sendAsync, Action<string>? log = null)
    {
        _sendAsync = sendAsync ?? throw new ArgumentNullException(nameof(sendAsync));
        _log = log;
        _thread = new Thread(PollLoop)
        {
            IsBackground = true,
            Name = "LeoAccess.ClipboardSync"
        };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;
        _lastText = TryReadClipboardText() ?? string.Empty;
        _thread.Start();
    }

    public void ApplyRemoteText(string text)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        text ??= string.Empty;
        if (text.Length > MaxTextLength)
            return;

        lock (_sync)
            _lastText = text;

        if (TryWriteClipboardText(text))
            _log?.Invoke($"Clipboard received {text.Length} character(s) from the remote side.");
    }

    private void PollLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var text = TryReadClipboardText() ?? string.Empty;
                var changed = false;
                lock (_sync)
                {
                    if (!string.Equals(_lastText, text, StringComparison.Ordinal))
                    {
                        _lastText = text;
                        changed = true;
                    }
                }

                if (changed && text.Length is > 0 and <= MaxTextLength)
                {
                    _ = SendAsync(text);
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"Clipboard monitor: {ex.Message}");
            }

            try
            {
                _cts.Token.WaitHandle.WaitOne(450);
            }
            catch
            {
                break;
            }
        }
    }

    private async Task SendAsync(string text)
    {
        try
        {
            await _sendAsync(text).ConfigureAwait(false);
            _log?.Invoke($"Clipboard sent {text.Length} character(s) to the remote side.");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Clipboard send failed: {ex.Message}");
        }
    }

    public static string? TryReadClipboardText()
    {
        if (!TryOpenClipboard())
            return null;
        try
        {
            var handle = GetClipboardData(CfUnicodeText);
            if (handle == IntPtr.Zero)
                return null;
            var pointer = GlobalLock(handle);
            if (pointer == IntPtr.Zero)
                return null;
            try
            {
                return Marshal.PtrToStringUni(pointer) ?? string.Empty;
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static bool TryWriteClipboardText(string text)
    {
        text ??= string.Empty;
        if (text.Length > MaxTextLength || !TryOpenClipboard())
            return false;

        IntPtr memory = IntPtr.Zero;
        try
        {
            if (!EmptyClipboard())
                return false;

            var bytes = (text.Length + 1) * sizeof(char);
            memory = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
            if (memory == IntPtr.Zero)
                return false;

            var pointer = GlobalLock(memory);
            if (pointer == IntPtr.Zero)
                return false;

            try
            {
                var chars = new char[text.Length + 1];
                text.CopyTo(0, chars, 0, text.Length);
                Marshal.Copy(chars, 0, pointer, chars.Length);
            }
            finally
            {
                GlobalUnlock(memory);
            }

            if (SetClipboardData(CfUnicodeText, memory) == IntPtr.Zero)
                return false;

            memory = IntPtr.Zero; // ownership transferred to the clipboard
            return true;
        }
        finally
        {
            if (memory != IntPtr.Zero)
                GlobalFree(memory);
            CloseClipboard();
        }
    }

    private static bool TryOpenClipboard()
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
                return true;
            Thread.Sleep(20);
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _cts.Cancel();
        try
        {
            if (_thread.IsAlive)
                _thread.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }
        _cts.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr memory);
}
