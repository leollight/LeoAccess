using LeoAccess.Backend.Services;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class AtRestProtectorTests
{
    [Fact]
    public void ProtectsStringsAndBytes_AndPassesLegacyValuesThrough()
    {
        var keysDir = Path.Combine(Path.GetTempPath(), "leoaccess-atrest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(keysDir);
        try
        {
            var provider = DataProtectionProvider.Create(new DirectoryInfo(keysDir));
            var protector = new AtRestProtector(provider);

            var cipher = protector.ProtectString("secret keys");
            Assert.StartsWith("LAP1:", cipher);
            Assert.NotEqual("secret keys", cipher);
            Assert.Equal("secret keys", protector.UnprotectString(cipher));
            Assert.Equal("legacy-plaintext", protector.UnprotectString("legacy-plaintext"));

            var bytes = new byte[] { 1, 2, 3, 4, 5 };
            var protectedBytes = protector.ProtectBytes(bytes)!;
            Assert.NotEqual(bytes, protectedBytes);
            Assert.Equal(bytes, protector.UnprotectBytes(protectedBytes));
            Assert.Equal(bytes, protector.UnprotectBytes(bytes));
        }
        finally
        {
            Directory.Delete(keysDir, recursive: true);
        }
    }
}
