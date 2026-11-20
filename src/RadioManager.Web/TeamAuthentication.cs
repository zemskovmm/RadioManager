using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using RadioManager.Backend;

namespace RadioManager.Web;

internal sealed class TeamAuthentication(IServiceProvider services, ILogger<TeamAuthentication> logger)
{
    internal static string? SessionEmail(ClaimsPrincipal? user) => user?.Identity?.IsAuthenticated == true
        && user.HasClaim("radiomanager:approved", "google")
        && !string.IsNullOrWhiteSpace(user.FindFirstValue(ClaimTypes.NameIdentifier))
        && long.TryParse(user.FindFirstValue("radiomanager:expires"), out var expires)
        && expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        ? user.FindFirstValue(ClaimTypes.Email) : null;

    internal Task<bool> IsApprovedAsync(ClaimsPrincipal? user, CancellationToken ct = default)
        => ApprovesEmailAsync(SessionEmail(user), ct);

    internal async Task<bool> ApprovesEmailAsync(string? email, CancellationToken ct = default)
    {
        if (email is null) return false;
        try { return (await services.GetRequiredService<ITeamAccessStore>().ReadAsync(ct)).Approves(email); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Do not log identity, configuration or provider exception details.
            logger.LogWarning("Team access could not be read; authentication denied.");
            return false;
        }
    }
}

internal sealed class TeamApprovalRequirement : IAuthorizationRequirement;

internal sealed class TeamApprovalHandler(TeamAuthentication authentication) : AuthorizationHandler<TeamApprovalRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, TeamApprovalRequirement requirement)
    {
        var ct = (context.Resource as HttpContext)?.RequestAborted ?? default;
        if (await authentication.IsApprovedAsync(context.User, ct)) context.Succeed(requirement);
    }
}
