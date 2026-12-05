using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace LeoAccess.Backend.Filters;

/// <summary>
/// Requires a valid step-up grant (header <c>X-Step-Up-Token</c>) for sensitive REST actions.
/// Enforcement is controlled by <c>Security:RequireStepUpForSensitiveOperations</c> (default true).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequireStepUpAttribute : Attribute, IAsyncActionFilter
{
    public const string HeaderName = "X-Step-Up-Token";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var service = context.HttpContext.RequestServices.GetRequiredService<Services.StepUpGrantService>();
        if (service.IsEnabled)
        {
            var userIdStr = context.HttpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? context.HttpContext.User.FindFirst("sub")?.Value;
            var token = context.HttpContext.Request.Headers[HeaderName].ToString();

            Guid.TryParse(userIdStr, out var userId);
            if (!await service.ValidateAsync(userId, token, context.HttpContext.RequestAborted))
            {
                context.Result = new ObjectResult(new
                {
                    error = "Re-authenticate to confirm this sensitive action.",
                    code = "step_up_required"
                })
                {
                    StatusCode = StatusCodes.Status403Forbidden
                };
                return;
            }
        }

        await next();
    }
}
