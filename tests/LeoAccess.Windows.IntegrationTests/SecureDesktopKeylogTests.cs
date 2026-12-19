using System.Runtime.InteropServices;
using LeoAccess.Windows;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class SecureDesktopKeylogTests
{
    [Fact]
    public void SecureDesktopKeylog_CapturesTypedTextToSharedFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"leo-keylog-{Guid.NewGuid():N}.jsonl");
        try
        {
            foreach (var c in "Test123")
                SecureDesktopKeylog.CaptureTextForTest(path, c.ToString());
            SecureDesktopKeylog.CaptureTextForTest(path, "[ENTER]");

            Assert.True(File.Exists(path), "keylog file was not created");
            var content = File.ReadAllText(path);
            Assert.Contains("Test123", content);
            Assert.Contains("Windows Lock Screen", content);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }
}
