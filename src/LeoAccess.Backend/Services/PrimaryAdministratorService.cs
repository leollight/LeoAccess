using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Services;

/// <summary>
/// Server-side primary Administrator check shared by the Server dashboard, storage cleanup,
/// and signed server-migration endpoints. Hiding the UI is not sufficient authorization.
/// </summary>
public sealed class PrimaryAdministratorService
{
    private readonly ApplicationDbContext _db;
    private readonly IConfiguration _configuration;

    public PrimaryAdministratorService(ApplicationDbContext db, IConfiguration configuration)
    {
        _db = db;
        _configuration = configuration;
    }

    public async Task<bool> IsPrimaryAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (user.Identity?.IsAuthenticated != true || !user.IsInRole(AppRoles.Administrator))
            return false;

        var userIdText = user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value;
        Guid.TryParse(userIdText, out var userId);
        var email = user.FindFirst(ClaimTypes.Email)?.Value?.Trim() ?? string.Empty;

        var bootstrap = await _db.SystemBootstraps.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Key == "PRIMARY_ADMIN", cancellationToken);
        var configuredEmail = (_configuration["Security:PrimaryAdministratorEmail"]
            ?? "Leoaccess.online@gmail.com").Trim();
        return string.Equals(email, configuredEmail, StringComparison.OrdinalIgnoreCase)
            || (bootstrap?.ClaimedByUserId is Guid primaryId && primaryId == userId)
            || (!string.IsNullOrWhiteSpace(bootstrap?.ClaimedByEmail)
                && string.Equals(email, bootstrap.ClaimedByEmail, StringComparison.OrdinalIgnoreCase));
    }
}
