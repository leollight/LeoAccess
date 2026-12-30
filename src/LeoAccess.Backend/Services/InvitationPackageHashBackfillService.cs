using LeoAccess.Backend.Services;
using LeoAccess.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LeoAccess.Backend.Services;

/// <summary>
/// One-time idempotent backfill for invitations created before AgentPackageSha256
/// existed. Runs in small batches so it never materializes many DOCX blobs at once.
/// </summary>
public sealed class InvitationPackageHashBackfillService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<InvitationPackageHashBackfillService> _log;

    public InvitationPackageHashBackfillService(
        IServiceScopeFactory scopeFactory,
        ILogger<InvitationPackageHashBackfillService> log)
    {
        _scopeFactory = scopeFactory;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var updated = 0;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            while (!stoppingToken.IsCancellationRequested)
            {
                var batch = await db.EnrolmentTokens
                    .Include(t => t.Document)
                    .Where(t => t.AgentPackageSha256 == null
                        && t.Document != null
                        && t.Document.DocumentBytes != null
                        && t.Document.DocumentBytes.Length > 0)
                    .OrderBy(t => t.Id)
                    .Take(4)
                    .ToListAsync(stoppingToken);

                if (batch.Count == 0)
                    break;

                foreach (var invitation in batch)
                {
                    var hash = InvitationDocumentService.TryExtractAgentPackageSha256(
                        invitation.Document?.DocumentBytes);
                    invitation.AgentPackageSha256 = string.IsNullOrWhiteSpace(hash)
                        ? string.Empty
                        : hash.ToLowerInvariant();
                    updated++;
                }

                await db.SaveChangesAsync(stoppingToken);
            }

            if (updated > 0)
                _log.LogInformation("Backfilled AgentPackageSha256 for {Count} invitation(s).", updated);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Invitation AgentPackageSha256 backfill failed; the next startup will retry.");
        }
    }
}
