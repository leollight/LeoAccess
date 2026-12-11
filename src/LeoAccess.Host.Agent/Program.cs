using System.Threading;
using LeoAccess.Host.Agent;

namespace LeoAccess.Host.Agent;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var options = AgentOptions.Parse(args);
        var log = new AgentLogger();

        if (options.Uninstall)
        {
            AgentRuntime.UninstallAsync(log).GetAwaiter().GetResult();
            return 0;
        }

        if (options.Install)
        {
            return AgentInstaller.Install(options, log);
        }

        using var mutex = new Mutex(
            initiallyOwned: true,
            name: BuildInstanceMutexName(),
            createdNew: out var createdNew);

        if (!createdNew)
            return 0;

        try
        {
            var runtime = new AgentRuntime(options, log);
            AgentRuntime.Instance = runtime;
            runtime.RunAsync().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            log.Error($"Agent crashed: {ex}");
            return 1;
        }
        finally
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch
            {
                // Already released.
            }
        }
    }

    private static string BuildInstanceMutexName()
    {
        var instance = Environment.GetEnvironmentVariable("LEOACCESS_AGENT_INSTANCE");
        if (string.IsNullOrWhiteSpace(instance))
            return @"Local\LeoAccess.Host.Agent.SingleInstance";

        var safe = new string(instance.Where(char.IsLetterOrDigit).ToArray());
        return string.IsNullOrEmpty(safe)
            ? @"Local\LeoAccess.Host.Agent.SingleInstance"
            : $@"Local\LeoAccess.Host.Agent.SingleInstance.{safe}";
    }
}
