using System.IO;
using LeoAccess.Controller.Services;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class ControllerConfigStoreMigrationTests
{
    private const string LegacyIp = "https://132.145.31.227";
    private const string LegacyFeed = "https://132.145.31.227/api/updates/latest";
    private const string DefaultEndpoint = "https://connect.leoaccess.online";

    [Fact]
    public void ExactLegacyEndpointAndFeed_AreMigrated_Once()
    {
        using var temp = new TempConfigStore();
        var store = temp.Store;
        store.Save(new ControllerConfiguration
        {
            BackendBaseUrl = LegacyIp,
            UpdateManifestUrl = LegacyFeed,
            LegacyIpEndpointMigrationCompleted = false
        });

        var migrated = store.Load();
        Assert.Equal(DefaultEndpoint, migrated.BackendBaseUrl);
        Assert.Equal($"{DefaultEndpoint}/api/updates/latest", migrated.UpdateManifestUrl);
        Assert.True(migrated.LegacyIpEndpointMigrationCompleted);

        migrated.BackendBaseUrl = LegacyIp;
        migrated.UpdateManifestUrl = LegacyFeed;
        store.Save(migrated);

        var loadedAgain = store.Load();
        Assert.Equal(LegacyIp, loadedAgain.BackendBaseUrl);
        Assert.Equal(LegacyFeed, loadedAgain.UpdateManifestUrl);
    }

    [Fact]
    public void CustomEndpoints_AreNotRewritten()
    {
        using var temp = new TempConfigStore();
        var store = temp.Store;
        store.Save(new ControllerConfiguration
        {
            BackendBaseUrl = "https://132.145.31.227:8443",
            UpdateManifestUrl = "https://132.145.31.227/custom/latest",
            LegacyIpEndpointMigrationCompleted = false
        });

        var loaded = store.Load();
        Assert.Equal("https://132.145.31.227:8443", loaded.BackendBaseUrl);
        Assert.Equal("https://132.145.31.227/custom/latest", loaded.UpdateManifestUrl);
        Assert.True(loaded.LegacyIpEndpointMigrationCompleted);
    }

    [Fact]
    public void ExactLegacyBackend_PreservesCustomUpdateFeed_AndViceVersa()
    {
        using var backendTemp = new TempConfigStore();
        backendTemp.Store.Save(new ControllerConfiguration
        {
            BackendBaseUrl = LegacyIp,
            UpdateManifestUrl = "https://feeds.example.com/leo/latest",
            LegacyIpEndpointMigrationCompleted = false
        });

        var backendMigrated = backendTemp.Store.Load();
        Assert.Equal(DefaultEndpoint, backendMigrated.BackendBaseUrl);
        Assert.Equal("https://feeds.example.com/leo/latest", backendMigrated.UpdateManifestUrl);

        using var feedTemp = new TempConfigStore();
        feedTemp.Store.Save(new ControllerConfiguration
        {
            BackendBaseUrl = "https://custom.example.com",
            UpdateManifestUrl = LegacyFeed,
            LegacyIpEndpointMigrationCompleted = false
        });

        var feedMigrated = feedTemp.Store.Load();
        Assert.Equal("https://custom.example.com", feedMigrated.BackendBaseUrl);
        Assert.Equal($"{DefaultEndpoint}/api/updates/latest", feedMigrated.UpdateManifestUrl);
    }

    [Fact]
    public void RememberedCredentialsAndRefreshToken_ArePreserved()
    {
        using var temp = new TempConfigStore();
        var store = temp.Store;

        store.SaveRememberedCredentials(LegacyIp, "person@example.com", "P@ssw0rd!2026");
        store.SaveRememberedSession(LegacyIp, "person@example.com", "refresh-token-value");
        store.Save(new ControllerConfiguration
        {
            BackendBaseUrl = LegacyIp,
            UpdateManifestUrl = LegacyFeed,
            LegacyIpEndpointMigrationCompleted = false
        });

        var migrated = store.Load();
        var credential = store.LoadRememberedCredentials();
        var session = store.LoadRememberedSession();

        Assert.Equal(DefaultEndpoint, migrated.BackendBaseUrl);
        Assert.NotNull(credential);
        Assert.Equal(DefaultEndpoint, credential!.BackendBaseUrl);
        Assert.Equal("person@example.com", credential.Identifier);
        Assert.Equal("P@ssw0rd!2026", credential.Password);
        Assert.NotNull(session);
        Assert.Equal(DefaultEndpoint, session!.BackendBaseUrl);
        Assert.Equal("person@example.com", session.Email);
        Assert.Equal("refresh-token-value", session.RefreshToken);
    }

    [Fact]
    public void DefaultEndpoint_IsTheConnectDomain()
    {
        Assert.Equal("https://connect.leoaccess.online", ControllerConfiguration.DefaultBackendBaseUrl);
    }

    private sealed class TempConfigStore : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            $"leo-config-migration-{Guid.NewGuid():N}");

        public TempConfigStore()
        {
            Directory.CreateDirectory(_directory);
            Store = new ControllerConfigStore(Path.Combine(_directory, "controller-config.json"));
        }

        public ControllerConfigStore Store { get; }

        public void Dispose()
        {
            try { Directory.Delete(_directory, recursive: true); } catch { }
        }
    }
}
