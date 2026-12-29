using System.IO;
using LeoAccess.Host.Agent;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class StageDHostUpdatePreservationTests
{
    [Fact]
    public void HostUpdateLauncher_SwapsProgramDirOnly_PreservesIdentityConfigAndUserFiles_AndRollsBackOnError()
    {
        var sandboxRoot = Path.Combine(Path.GetTempPath(), $"leoaccess-host-update-test-{Guid.NewGuid():N}");
        var dataRoot = Path.Combine(sandboxRoot, "LeoAccess");
        var programDir = Path.Combine(sandboxRoot, "Programs", "LeoAccess");
        var payloadDir = Path.Combine(sandboxRoot, "StagedPayload");
        var userDesktopDir = Path.Combine(sandboxRoot, "UserFiles");

        try
        {
            Directory.CreateDirectory(Path.Combine(dataRoot, "HostSecrets"));
            Directory.CreateDirectory(programDir);
            Directory.CreateDirectory(payloadDir);
            Directory.CreateDirectory(userDesktopDir);

            var configPath = Path.Combine(dataRoot, "agent-config.json");
            var identityPath = Path.Combine(dataRoot, "HostSecrets", "device-identity.dat");
            var userDocPath = Path.Combine(userDesktopDir, "important-report.docx");

            File.WriteAllText(configPath, "{\"deviceId\":\"11111111-1111-1111-1111-111111111111\",\"backendBaseUrl\":\"https://host.example\"}");
            byte[] originalKeyBytes = [0x01, 0x02, 0x03, 0x04, 0xAA, 0xBB];
            File.WriteAllBytes(identityPath, originalKeyBytes);
            File.WriteAllText(userDocPath, "KEEP-ME-INTACT");

            File.WriteAllText(Path.Combine(programDir, "LeoAccess.Host.Agent.exe"), "OLD-BINARY-1.1.6");
            File.WriteAllText(Path.Combine(payloadDir, "LeoAccess.Host.Agent.exe"), "NEW-BINARY-1.2.0");
            File.WriteAllText(Path.Combine(payloadDir, "new-module.dll"), "NEW-MODULE");

            // 1. Fault injected before finalising -> must roll back ProgramDir cleanly without touching identity/config/user files
            var (failOk, rolledBack, _) = HostUpdateLauncher.ApplyStagedPayloadWithRollback(
                payloadDir,
                programDir,
                "LeoAccess.Host.Agent.exe",
                beforeFinalizeHook: _ => throw new IOException("Simulated swap failure"));
            Assert.False(failOk);
            Assert.True(rolledBack);
            Assert.Equal("OLD-BINARY-1.1.6", File.ReadAllText(Path.Combine(programDir, "LeoAccess.Host.Agent.exe")));
            Assert.False(File.Exists(Path.Combine(programDir, "new-module.dll")));

            // 2. Clean swap -> updates ProgramDir while preserving agent-config.json, device-identity.dat, and user files
            var (success, wasRolledBack, msg) = HostUpdateLauncher.ApplyStagedPayloadWithRollback(
                payloadDir,
                programDir,
                "LeoAccess.Host.Agent.exe");
            Assert.True(success, msg);
            Assert.False(wasRolledBack);
            Assert.Equal("NEW-BINARY-1.2.0", File.ReadAllText(Path.Combine(programDir, "LeoAccess.Host.Agent.exe")));
            Assert.True(File.Exists(Path.Combine(programDir, "new-module.dll")));

            Assert.Contains("11111111-1111-1111-1111-111111111111", File.ReadAllText(configPath));
            Assert.Equal(originalKeyBytes, File.ReadAllBytes(identityPath));
            Assert.Equal("KEEP-ME-INTACT", File.ReadAllText(userDocPath));

            // 3. Batch script preserves an HTTPS --server argument and targets ProgramDir
            var script = HostUpdateLauncher.BuildFileUpdaterScript(
                payloadDir,
                Path.Combine(sandboxRoot, "Staging"),
                programDir,
                "LeoAccess.Host.Agent.exe",
                processId: 4242,
                serverUrl: "https://server.leoaccess.test");
            Assert.Contains("--server \"https://server.leoaccess.test\"", script);
            Assert.Contains(programDir, script);
            Assert.Contains(":rollback", script);

            // 4. A non-HTTPS or malformed server URL is dropped rather than passed
            //    to the relaunched agent (which only trusts HTTPS backends).
            var insecureScript = HostUpdateLauncher.BuildFileUpdaterScript(
                payloadDir,
                Path.Combine(sandboxRoot, "Staging"),
                programDir,
                "LeoAccess.Host.Agent.exe",
                processId: 4242,
                serverUrl: "http://server.leoaccess.test");
            Assert.DoesNotContain("--server", insecureScript);

            // 5. cmd.exe metacharacters and environment-variable expansions are rejected.
            foreach (var hostile in new[]
                     {
                         "https://server.leoaccess.test/%PATH%",
                         "https://server.leoaccess.test/?next=%OS%",
                         "https://server.leoaccess.test/a&calc",
                         "https://server.leoaccess.test/a|calc",
                         "https://server.leoaccess.test/a^calc",
                         "https://server.leoaccess.test/a<b>",
                         "https://server.leoaccess.test/a\r\ncalc",
                         "https://server.leoaccess.test/\"calc\""
                     })
            {
                var hostileScript = HostUpdateLauncher.BuildFileUpdaterScript(
                    payloadDir,
                    Path.Combine(sandboxRoot, "Staging"),
                    programDir,
                    "LeoAccess.Host.Agent.exe",
                    processId: 4242,
                    serverUrl: hostile);
                Assert.DoesNotContain("--server", hostileScript);
            }

            // 6. A safe HTTPS sub-path is preserved.
            var pathScript = HostUpdateLauncher.BuildFileUpdaterScript(
                payloadDir,
                Path.Combine(sandboxRoot, "Staging"),
                programDir,
                "LeoAccess.Host.Agent.exe",
                processId: 4242,
                serverUrl: "https://server.leoaccess.test/leo");
            Assert.Contains("--server \"https://server.leoaccess.test/leo\"", pathScript);
        }
        finally
        {
            try { Directory.Delete(sandboxRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MachineWideHost_UsesFileUpdaterAndCarriesTrayIcon()
    {
        var sandboxRoot = Path.Combine(Path.GetTempPath(), $"leoaccess-host-machine-update-{Guid.NewGuid():N}");
        var payloadDir = Path.Combine(sandboxRoot, "StagedPayload");
        var machineHostDir = Path.Combine(sandboxRoot, "ProgramFiles", "LeoAccess", "Host");
        try
        {
            Directory.CreateDirectory(Path.Combine(payloadDir, "Assets"));
            Directory.CreateDirectory(machineHostDir);
            File.WriteAllText(Path.Combine(payloadDir, "LeoAccess.Host.Agent.exe"), "NEW-AGENT");
            File.WriteAllBytes(Path.Combine(payloadDir, "Assets", "blank.ico"), [0x00, 0x00, 0x02, 0x00]);
            File.WriteAllText(Path.Combine(machineHostDir, "LeoAccess.Host.Service.exe"), "SERVICE");
            File.WriteAllText(Path.Combine(machineHostDir, "LeoAccess.Host.Agent.exe"), "OLD-AGENT");

            Assert.True(AgentRuntime.IsMachineWideAgentDirectory(machineHostDir));
            Assert.False(AgentRuntime.IsMachineWideAgentDirectory(payloadDir));

            var script = HostUpdateLauncher.BuildFileUpdaterScript(
                payloadDir,
                Path.Combine(sandboxRoot, "Staging"),
                machineHostDir,
                "LeoAccess.Host.Agent.exe",
                processId: 4242,
                serverUrl: "https://server.leoaccess.test");

            Assert.Contains(Path.Combine(machineHostDir, "Assets", "blank.ico"), script);
        }
        finally
        {
            try { Directory.Delete(sandboxRoot, recursive: true); } catch { }
        }
    }
}
