using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Configuration;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api/server-migration")]
public sealed class ServerMigrationController : ControllerBase
{
    private readonly ServerMigrationService _migrationService;
    private readonly PrimaryAdministratorService _primaryAdministrator;

    public ServerMigrationController(ServerMigrationService migrationService, PrimaryAdministratorService primaryAdministrator)
    {
        _migrationService = migrationService;
        _primaryAdministrator = primaryAdministrator;
    }

    private string CurrentOrigin => $"{Request.Scheme}://{Request.Host}".TrimEnd('/');

    [HttpGet("config")]
    [Authorize]
    public async Task<ActionResult<SignedServerConfigDto>> GetSignedConfig(CancellationToken cancellationToken)
    {
        if (!await _primaryAdministrator.IsPrimaryAsync(User, cancellationToken)) return Forbid();
        var signed = await _migrationService.BuildSignedConfigAsync(CurrentOrigin, cancellationToken);
        return Ok(signed);
    }

    [HttpGet("status")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<ServerMigrationStatusDto>> GetStatus(CancellationToken cancellationToken)
    {
        if (!await _primaryAdministrator.IsPrimaryAsync(User, cancellationToken)) return Forbid();
        var status = await _migrationService.GetStatusAsync(CurrentOrigin, cancellationToken);
        return Ok(status);
    }

    [HttpPost("test-endpoint")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<TestServerEndpointResultDto>> TestEndpoint(
        [FromBody] TestServerEndpointRequestDto request,
        CancellationToken cancellationToken)
    {
        if (!await _primaryAdministrator.IsPrimaryAsync(User, cancellationToken)) return Forbid();
        var result = await _migrationService.TestReplacementEndpointAsync(request?.TargetBackendBaseUrl ?? string.Empty, cancellationToken);
        return Ok(result);
    }

    [HttpPost("stage")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<ServerMigrationStatusDto>> StageMigration(
        [FromBody] StageServerMigrationRequestDto request,
        CancellationToken cancellationToken)
    {
        if (!await _primaryAdministrator.IsPrimaryAsync(User, cancellationToken)) return Forbid();
        var actor = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var (statusCode, error, status) = await _migrationService.StageMigrationAsync(
            request?.ReplacementBackendBaseUrl ?? string.Empty,
            request?.Reason,
            actor,
            CurrentOrigin,
            cancellationToken);
        if (status is null)
            return StatusCode(statusCode, new { error });
        return Ok(status);
    }

    [HttpPost("commit")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<ServerMigrationStatusDto>> CommitMigration(
        [FromBody] CommitOrRollbackMigrationRequestDto? request,
        CancellationToken cancellationToken)
    {
        if (!await _primaryAdministrator.IsPrimaryAsync(User, cancellationToken)) return Forbid();
        var actor = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var (statusCode, error, status) = await _migrationService.CommitMigrationAsync(
            request?.Reason,
            actor,
            CurrentOrigin,
            cancellationToken);
        if (status is null)
            return StatusCode(statusCode, new { error });
        return Ok(status);
    }

    [HttpPost("rollback")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<ServerMigrationStatusDto>> RollbackMigration(
        [FromBody] CommitOrRollbackMigrationRequestDto? request,
        CancellationToken cancellationToken)
    {
        if (!await _primaryAdministrator.IsPrimaryAsync(User, cancellationToken)) return Forbid();
        var actor = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var (statusCode, error, status) = await _migrationService.RollbackMigrationAsync(
            request?.Reason,
            actor,
            CurrentOrigin,
            cancellationToken);
        if (status is null)
            return StatusCode(statusCode, new { error });
        return Ok(status);
    }
}
