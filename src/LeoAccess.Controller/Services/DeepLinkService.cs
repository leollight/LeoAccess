using System.IO;
using System.IO.Pipes;
using System.Text;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Receives validated leoaccess:// notifications from a second application instance.
/// Only page slugs are carried; no authentication tokens are accepted in a URL.
/// </summary>
public sealed class DeepLinkService : IDisposable
{
    private static string ResolvePipeName() =>
        "LeoAccess.Controller.DeepLink" + ControllerConfigStore.ResolveIsolatedInstanceSuffix();
    private static readonly HashSet<string> AllowedTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        "account", "wallet", "connections", "hosts", "support", "profile"
    };

    private readonly CancellationTokenSource _cts = new();
    private Task? _listener;

    public void Start(Action<string> onLink)
    {
        if (_listener is not null)
            return;

        _listener = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        ResolvePipeName(),
                        PipeDirection.In,
                        maxNumberOfServerInstances: 1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(_cts.Token);
                    using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: false);
                    var line = await reader.ReadLineAsync(_cts.Token);
                    if (!string.IsNullOrWhiteSpace(line) && TryParseTarget(line, out var target))
                        onLink(target);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (IOException)
                {
                    // Another instance may still be closing; keep the listener alive.
                }
                catch
                {
                    // A malformed link must never terminate the listener.
                }
            }
        });
    }

    public static bool ForwardToRunningInstance(string rawLink, TimeSpan? timeout = null)
    {
        if (!TryParseTarget(rawLink, out var target))
            return false;

        try
        {
            using var client = new NamedPipeClientStream(".", ResolvePipeName(), PipeDirection.Out);
            client.Connect((int)(timeout ?? TimeSpan.FromSeconds(1.5)).TotalMilliseconds);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: false);
            writer.WriteLine($"leoaccess://open?target={target}");
            writer.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryParseTarget(string? rawLink, out string target)
    {
        target = "account";
        if (string.IsNullOrWhiteSpace(rawLink)
            || !Uri.TryCreate(rawLink.Trim(), UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "leoaccess", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(uri.Host, "open", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Host, "account", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Host, "open-account", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var requested = query["target"]?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(requested) && AllowedTargets.Contains(requested))
            target = requested;
        return true;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
