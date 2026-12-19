using LeoAccess.Controller.Services;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class FileProtectionCleanupTests
{
    [Fact]
    public void LockAll_ClearsUnlockedStateAndDecryptedTempViews()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-protection-clean-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var protection = new LocalFileProtection(root);
            protection.SetAccount("CLEAN01");
            var hostId = Guid.NewGuid();
            const string hostName = "Cleanup Host";
            var configured = protection.SetPin(hostId, hostName, "2468");
            Assert.True(configured.Success, configured.Error);

            var plain = Path.Combine(root, "photo.jpg");
            File.WriteAllText(plain, "sensitive-view");
            var protectedPath = protection.ProtectFile(hostId, hostName, plain);
            var openTemp = protection.DecryptToOpenTemp(hostId, hostName, protectedPath);
            Assert.True(File.Exists(openTemp));

            protection.LockAll();

            Assert.False(protection.GetStatus(hostId, hostName).Unlocked);
            var tempDir = Path.Combine(root, "OpenTemp");
            Assert.True(!Directory.Exists(tempDir) || !Directory.EnumerateFiles(tempDir).Any(),
                "Decrypted viewer temp files must be removed by LockAll.");
            protection.Dispose();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
