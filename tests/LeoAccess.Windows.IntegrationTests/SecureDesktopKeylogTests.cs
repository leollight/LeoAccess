using System.Runtime.InteropServices;
using LeoAccess.Contracts.Devices;
using LeoAccess.Host.Agent;
using LeoAccess.Windows;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class SecureDesktopKeylogTests
{
    [Fact]
    public void UnicodeInjection_IsTranslatedAsLiteralTextByBothKeyloggers()
    {
        // Generic SendInput text uses VK 0 and stores the UTF-16 code unit in wScan.
        Assert.Equal("A", SecureDesktopKeylog.TranslateKey(0, 'A'));
        Assert.Equal("\u00E9", SecureDesktopKeylog.TranslateKey(0, '\u00E9'));
        Assert.Null(SecureDesktopKeylog.TranslateKey(0, 0x0D));

        using var keylogger = new Keylogger(
            _ => Task.FromResult(true),
            new AgentLogger());
        Assert.Equal("Z", keylogger.TranslateKey(0, 'Z'));
        Assert.Equal("\u20AC", keylogger.TranslateKey(0, '\u20AC'));
        Assert.Null(keylogger.TranslateKey(0, 0x09));
    }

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
