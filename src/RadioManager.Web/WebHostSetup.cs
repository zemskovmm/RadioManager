using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using RadioManager.Backend;
using RadioManager.Web.Components;

namespace RadioManager.Web;

internal static class WebHostSetup
{
    internal const string ApprovedPolicy = "ApprovedGoogleUser";
    internal static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true).AddEnvironmentVariables();
        // Authentication handlers can emit provider errors. Routine host logs must not record callbacks, tokens or configuration.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Critical);
        builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Critical);
        var settings = PrivateSettings.Read(builder.Configuration);
        builder.Services.AddSingleton(settings);
        builder.Services.AddDataProtection().SetApplicationName("RadioManager.Web").PersistKeysToFileSystem(new DirectoryInfo(settings.Keys));
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = "__Host-RadioManager"; o.Cookie.HttpOnly = true;
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always; o.Cookie.SameSite = SameSiteMode.Lax;
                o.ExpireTimeSpan = TimeSpan.FromHours(8); o.SlidingExpiration = false;
                o.LoginPath = "/auth/sign-in"; o.AccessDeniedPath = "/auth/denied";
                o.Events.OnValidatePrincipal = context =>
                {
                    if (!IsApproved(context.Principal, settings)) context.RejectPrincipal();
                    return Task.CompletedTask;
                };
            })
            .AddGoogle(o =>
            {
                o.ClientId = settings.ClientId; o.ClientSecret = settings.ClientSecret;
                o.SaveTokens = false; o.CallbackPath = "/signin-google";
                o.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
                o.Events.OnCreatingTicket = context =>
                {
                    // This JSON came from Google's authenticated user-info backchannel, never browser query claims.
                    var user = context.User;
                    if (!user.TryGetProperty("email_verified", out var verified) || verified.ValueKind != System.Text.Json.JsonValueKind.True
                        || !settings.Approves(context.Principal?.FindFirstValue(ClaimTypes.Email))
                        || string.IsNullOrWhiteSpace(context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier)))
                        // GoogleHandler returns a ticket after this event; throwing is required to abort it.
                        throw new AuthenticationFailureException("Google identity is not approved.");
                    else
                    {
                        context.Identity!.AddClaim(new Claim("radiomanager:approved", "google"));
                        context.Identity.AddClaim(new Claim("radiomanager:expires", DateTimeOffset.UtcNow.AddHours(8).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    }
                    return Task.CompletedTask;
                };
                o.Events.OnRemoteFailure = context =>
                {
                    context.HandleResponse(); context.Response.Redirect("/auth/denied"); return Task.CompletedTask;
                };
            });
        builder.Services.AddAuthorization(o =>
        {
            var policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(c => IsApproved(c.User, settings)).Build();
            o.AddPolicy(ApprovedPolicy, policy); o.DefaultPolicy = policy; o.FallbackPolicy = policy;
        });
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddScoped<AuthenticationStateProvider, CircuitAuthentication>();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents(o => o.DetailedErrors = false);
        var store = new ManagedAttachmentStore(settings.Attachments);
        builder.Services.AddSingleton(store);
        builder.Services.AddScoped(_ => new TopicService(settings.Connection, store));
        builder.Services.AddScoped(_ => new EpisodeService(settings.Connection));
        builder.Services.AddScoped(_ => new CompositionService(settings.Connection));
        builder.Services.AddScoped(_ => new ProcessingService(settings.Connection));
        var vectorServices = VectorServices.OptionalFromEnvironment();
        if (vectorServices is not null) builder.Services.AddSingleton(vectorServices);
        builder.Services.AddScoped(_ => vectorServices?.Retrieval(settings.Connection) ?? new HybridSearchService(settings.Connection));
        builder.Services.AddHostedService<StorageReadiness>();
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            // Deploy directly with TLS or a loopback TLS tunnel; arbitrary forwarded headers are deliberately not trusted.
            if (!context.Request.IsHttps || !string.Equals(context.Request.Host.Value, settings.Origin.Authority, StringComparison.OrdinalIgnoreCase))
            { context.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next();
        });
        app.UseExceptionHandler(error => error.Run(async c => { c.Response.StatusCode = 500; await c.Response.WriteAsync("The request failed. Contact the operator."); }));
        app.UseHsts();
        app.UseAuthentication(); app.UseAuthorization(); app.UseAntiforgery();
        app.MapGet("/auth/sign-in", (string? returnUrl) => Results.Challenge(new AuthenticationProperties { RedirectUri = LocalReturn(returnUrl) }, [GoogleDefaults.AuthenticationScheme])).AllowAnonymous();
        app.MapGet("/auth/denied", () => Results.Content("Access denied. Ask the operator to approve your Google email. <a href='/auth/sign-in'>Sign in</a>", "text/html", statusCode: 403)).AllowAnonymous();
        app.MapPost("/auth/sign-out", async (HttpContext context, IAntiforgery antiforgery) =>
        {
            try { await antiforgery.ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException) { return Results.BadRequest("Invalid form. Reload the page and try again."); }
            await context.SignOutAsync();
            return Results.LocalRedirect("/auth/signed-out");
        }).RequireAuthorization(ApprovedPolicy);
        app.MapGet("/auth/signed-out", () => Results.Content("Signed out. <a href='/auth/sign-in'>Sign in with Google</a>", "text/html")).AllowAnonymous();
        app.MapGet("/topics/{topicId:guid}/attachments/{attachmentId:guid}", async (Guid topicId, Guid attachmentId, bool? download, TopicService topics, HttpContext context) =>
        {
            var topic = await topics.GetAsync(topicId, context.RequestAborted);
            var attachment = topic?.Attachments.SingleOrDefault(a => a.Id == attachmentId);
            if (attachment is null) return Results.NotFound();
            try
            {
                var stream = await topics.OpenAttachmentAsync(topicId, attachmentId, context.RequestAborted);
                var media = AttachmentPresentation.InlineMedia(attachment.MediaType);
                context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
                return Results.Stream(stream, media ?? "application/octet-stream",
                    download == true || media is null ? "attachment" + AttachmentPresentation.Extension(media) : null,
                    enableRangeProcessing: false);
            }
            catch (Exception ex) when (ex is KeyNotFoundException or FileNotFoundException) { return Results.NotFound(); }
        }).RequireAuthorization(ApprovedPolicy);
        app.MapStaticAssets().RequireAuthorization(ApprovedPolicy);
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode().RequireAuthorization(ApprovedPolicy);
        return app;
    }
    internal static string LocalReturn(string? value) => value is not null && value.StartsWith('/') && !value.StartsWith("//")
        && !value.Contains('\\') && !value.Any(char.IsControl) && !value.StartsWith("/auth", StringComparison.OrdinalIgnoreCase)
        && !value.StartsWith("/signin-google", StringComparison.OrdinalIgnoreCase) ? value : "/";
    internal static bool IsApproved(ClaimsPrincipal? user, PrivateSettings settings) => user?.Identity?.IsAuthenticated == true
        && user.HasClaim("radiomanager:approved", "google") && settings.Approves(user.FindFirstValue(ClaimTypes.Email))
        && !string.IsNullOrWhiteSpace(user.FindFirstValue(ClaimTypes.NameIdentifier))
        && long.TryParse(user.FindFirstValue("radiomanager:expires"), out var expires) && expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}
