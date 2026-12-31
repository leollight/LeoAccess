using System.Net.Http;
using System.Net.Http.Json;
using LeoAccess.Contracts.Devices;
using LeoAccess.Windows;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Best-effort lifecycle telemetry reporter for Host Agent installation and enrolment.
/// Keeps the backend and Controller informed of real progress, permanent failures, and
/// cancellations so invitations never remain silently stuck at "Installation started".
/// </summary>
public static class InvitationLifecycleReporter
{
    private static readonly HttpClient SharedClient = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static async Task<bool> ReportAsync(
        HttpClient? existingClient,
        string? serverUrl,
        string? token,
        InvitationLifecycleState state,
        string? reason,
        CancellationToken ct = default,
        int maxAttempts = 2,
        TimeSpan? attemptTimeout = null,
        string? supersededToken = null)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;

        maxAttempts = Math.Max(1, maxAttempts);
        var timeout = attemptTimeout ?? TimeSpan.FromSeconds(8);

        try
        {
            HttpClient client;
            Uri endpoint;
            if (existingClient is not null && existingClient.BaseAddress is not null)
            {
                client = existingClient;
                endpoint = new Uri(existingClient.BaseAddress, "/api/invitations/lifecycle");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(serverUrl)
                    || !Uri.TryCreate(serverUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var baseUri)
                    || baseUri.Scheme is not ("http" or "https"))
                {
                    return false;
                }

                client = SharedClient;
                endpoint = new Uri(baseUri, "api/invitations/lifecycle");
            }

            var payload = new InvitationLifecycleReportDto(
                token.Trim(),
                state,
                reason,
                Environment.MachineName,
                TryGetMachineHardwareId(),
                supersededToken?.Trim());
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attemptCts.CancelAfter(timeout);
                    using var response = await client.PostAsJsonAsync(endpoint, payload, AgentJson.Options, attemptCts.Token);
                    if (response.IsSuccessStatusCode)
                        return true;

                    // Do not retry permanent 4xx rejections.
                    if ((int)response.StatusCode is >= 400 and < 500)
                        return false;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return false;
                }
                catch
                {
                    if (attempt < maxAttempts)
                    {
                        try { await Task.Delay(250, ct); } catch { return false; }
                    }
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public static void ReportBestEffortSync(
        string? serverUrl,
        string? token,
        InvitationLifecycleState state,
        string? reason,
        string? supersededToken = null)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token))
            return;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            ReportAsync(
                null,
                serverUrl,
                token,
                state,
                reason,
                cts.Token,
                maxAttempts: 1,
                attemptTimeout: TimeSpan.FromSeconds(4),
                supersededToken: supersededToken)
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            // Never block or crash installation if telemetry cannot be delivered.
        }
    }

    private static string? TryGetMachineHardwareId()
    {
        try
        {
            var hardwareId = WindowsAclSecurity.GetHashedMachineHardwareId();
            return string.IsNullOrWhiteSpace(hardwareId) ? null : hardwareId;
        }
        catch
        {
            return null;
        }
    }
}
