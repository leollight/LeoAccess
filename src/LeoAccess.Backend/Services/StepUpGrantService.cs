using Microsoft.EntityFrameworkCore;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Services;

public sealed record StepUpGrantResult(string Token, DateTimeOffset ExpiresAt);

/// <summary>
/// Server-enforced step-up re-authentication: a short-lived opaque token (hashed at rest) that
/// must accompany sensitive REST calls (X-Step-Up-Token) and hub device commands.
/// </summary>
public sealed class StepUpGrantService
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly ApplicationDbContext _db;
    private readonly ITokenService _tokenService;
    private readonly IConfiguration _configuration;

    public StepUpGrantService(ApplicationDbContext db, ITokenService tokenService, IConfiguration configuration)
    {
        _db = db;
        _tokenService = tokenService;
        _configuration = configuration;
    }

    /// <summary>Disable only for automated tests/local tooling via configuration.</summary>
    public bool IsEnabled =>
        _configuration.GetValue("Security:RequireStepUpForSensitiveOperations", true);

    public async Task<StepUpGrantResult> IssueAsync(Guid userId, string remoteIp, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.Add(Lifetime);
        var (rawToken, tokenHash) = _tokenService.IssuePrefixedOpaqueToken("STP", 32);

        if (_db.Database.IsRelational())
        {
            await _db.StepUpGrants
                .Where(g => g.ExpiresAt <= now)
                .ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            var stale = await _db.StepUpGrants.Where(g => g.ExpiresAt <= now).ToListAsync(cancellationToken);
            if (stale.Count > 0)
                _db.StepUpGrants.RemoveRange(stale);
        }

        _db.StepUpGrants.Add(new StepUpGrantEntity
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TokenHash = tokenHash,
            CreatedAt = now,
            ExpiresAt = expiresAt,
            CreatedByIp = remoteIp
        });
        await _db.SaveChangesAsync(cancellationToken);
        return new StepUpGrantResult(rawToken, expiresAt);
    }

    public async Task<bool> ValidateAsync(Guid userId, string? rawToken, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
            return true;
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(rawToken))
            return false;

        var hash = _tokenService.HashOpaqueToken(rawToken.Trim());
        var now = DateTimeOffset.UtcNow;
        return await _db.StepUpGrants.AsNoTracking()
            .AnyAsync(g => g.UserId == userId && g.TokenHash == hash && g.ExpiresAt > now, cancellationToken);
    }
}
