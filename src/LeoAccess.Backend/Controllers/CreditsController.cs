using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Credits;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api/credits")]
[Authorize(Policy = "UserAuthenticated")]
public sealed class CreditsController : ControllerBase
{
    private readonly HostCreditService _creditService;

    public CreditsController(HostCreditService creditService)
    {
        _creditService = creditService;
    }

    [HttpGet("wallet")]
    public async Task<ActionResult<HostCreditWalletDto>> GetWallet(CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId) || userId == Guid.Empty)
            return Unauthorized();

        var wallet = await _creditService.GetWalletAsync(userId, cancellationToken);
        return Ok(wallet);
    }
}
