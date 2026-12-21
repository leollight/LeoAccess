using System.IO;
using System.Net.Http;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Controller.Services;
using LeoAccess.Host.Service;
using LeoAccess.Host.Service.Configuration;
using LeoAccess.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class ServerMigrationApplyParityTests
{
    [Fact]
    public async Task ControllerAndHost_RejectLegacyUnverifiedMigration()
    {
        var runtime = BuildRuntimeConfig(new SignedServerConfigDto(
            "https://rdp-next.example.com",
            null,
            "Active",
            ConfigVersion: 2,
            IssuedAtUtc: DateTimeOffset.UtcNow,
            SignatureBase64: "legacy-hmac-value",
            SignatureAlgorithm: string.Empty,
            KeyId: string.Empty,
            ExpiresAtUtc: null));

        var tempRoot = Path.Combine(Path.GetTempPath(), $"leo-migration-parity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var controllerStore = new ControllerConfigStore(Path.Combine(tempRoot, "controller.json"));
            await using (var controller = new SessionClient(controllerStore))
            {
                Assert.False(await controller.TryApplySignedServerMigrationAsync(runtime));
            }

            var hostConfig = new DeviceConfiguration
            {
                BackendBaseUrl = "https://current.example",
                DeviceId = Guid.NewGuid(),
                DeviceDisplayName = "Parity Host"
            };
            var hostStore = new PortableDeviceConfigStore(
                Path.Combine(tempRoot, "host"),
                applyRestrictedWindowsAcl: false);
            hostStore.Save(hostConfig);
            using var host = new HostWorker(
                NullLogger<HostWorker>.Instance,
                hostConfig,
                hostStore,
                new DeviceIdentityService(),
                new StubHttpClientFactory(),
                new HostWorkerOptions(),
                serverMigrationVerifier: ServerMigrationSignatureVerifier.Default);

            Assert.False(await host.TryApplySignedServerMigrationAsync(runtime, CancellationToken.None));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static RuntimeConfigurationDto BuildRuntimeConfig(SignedServerConfigDto migration) =>
        new(
            Environment: "Production",
            BackendBaseUrl: "https://current.example",
            SignallingHubUrl: "https://current.example/hubs/signalling",
            RelayOnly: false,
            TurnConfigured: false,
            Turn: null,
            StunUrls: null,
            ServerMigration: migration);

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
