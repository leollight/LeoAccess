using System.IO;
using System.Runtime.CompilerServices;

namespace LeoAccess.Windows.IntegrationTests;

internal static class TestEnvironmentIsolation
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Keep Controller gallery/keylog/protection data away from the signed-in
        // Windows profile so local tests can never see a real user's encrypted vault
        // or prompt for a production PIN.
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LEOACCESS_CONTROLLER_ROOT")))
            return;

        var root = Path.Combine(Path.GetTempPath(), $"leoaccess-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("LEOACCESS_CONTROLLER_ROOT", root);
    }
}
