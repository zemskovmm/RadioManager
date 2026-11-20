using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace RadioManager.Web;

internal sealed class CircuitAuthentication(ILoggerFactory loggerFactory, TeamAuthentication authentication) : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);
    protected override Task<bool> ValidateAuthenticationStateAsync(AuthenticationState authenticationState, CancellationToken cancellationToken)
        => authentication.IsApprovedAsync(authenticationState.User, cancellationToken);
}
