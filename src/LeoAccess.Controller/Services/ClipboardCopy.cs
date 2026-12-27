using System.Threading;

namespace LeoAccess.Controller.Services;

/// <summary>
/// WPF clipboard writes can fail transiently when another process has the Windows
/// clipboard open. Retry briefly, then report the real failure instead of silently
/// leaving the previous clipboard contents in place.
/// </summary>
public static class ClipboardCopy
{
    public static bool TrySetText(string text, out string error)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                System.Windows.Clipboard.SetDataObject(text, copy: true);
                try { System.Windows.Clipboard.Flush(); } catch { }
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                last = ex;
                Thread.Sleep(60);
            }
        }

        error = last?.Message ?? "The Windows clipboard is busy.";
        return false;
    }
}
