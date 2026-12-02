using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Web.Components;

namespace RadioManager.Web;

internal static class WebHostSetup
{
    internal const string ApprovedPolicy = "ApprovedGoogleUser";
    internal static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true).AddEnvironmentVariables();
        // Aspire also runs build output in Production; load its generated asset manifest.
        builder.WebHost.UseStaticWebAssets();
        // Authentication handlers can emit provider errors. Routine host logs must not record callbacks, tokens or configuration.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Critical);
        builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Critical);
        var settings = PrivateSettings.Read(builder.Configuration);
        builder.Services.AddSingleton(settings);
        var protection = builder.Services.AddDataProtection().SetApplicationName("RadioManager.Web");
        builder.Services.Configure<ForwardedHeadersOptions>(o => CloudHosting.ConfigureForwarding(o, settings.IngressNetworks));
        // Never let ASPNETCORE_FORWARDEDHEADERS_ENABLED install an unconstrained early middleware.
        // The explicit ACA branch below owns raw-header validation and middleware ordering.
        builder.Configuration["FORWARDEDHEADERS_ENABLED"] = "false";
        var seed = new TeamAccess(settings.Emails,
            PrivateSettings.ReadTelegramSeed(builder.Configuration["RADIOMANAGER_TELEGRAM_USERS"], optional: !settings.AzureStorage));
        if (settings.AzureStorage)
        {
            CloudHosting.AddServices(builder, protection);
            builder.Services.AddSingleton<ITeamAccessStore>(sp => new CloudTeamAccessStore(sp.GetRequiredService<AzureWorkspace>(), seed));
        }
        else
        {
            protection.PersistKeysToFileSystem(new DirectoryInfo(settings.LocalStorage!.Keys));
            builder.Services.AddSingleton<ITeamAccessStore>(_ => new SqlTeamAccessStore(settings.LocalStorage.Connection, seed));
        }
        builder.Services.AddScoped<TeamAuthentication>();
        builder.Services.AddScoped<IAuthorizationHandler, TeamApprovalHandler>();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = "__Host-RadioManager"; o.Cookie.HttpOnly = true;
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always; o.Cookie.SameSite = SameSiteMode.Lax;
                o.ExpireTimeSpan = TimeSpan.FromHours(8); o.SlidingExpiration = false;
                o.LoginPath = "/auth/sign-in"; o.AccessDeniedPath = "/auth/denied";
                o.Events.OnValidatePrincipal = async context =>
                {
                    var auth = context.HttpContext.RequestServices.GetRequiredService<TeamAuthentication>();
                    if (!await auth.IsApprovedAsync(context.Principal, context.HttpContext.RequestAborted)) context.RejectPrincipal();
                };
            })
            .AddGoogle(o =>
            {
                o.ClientId = settings.ClientId; o.ClientSecret = settings.ClientSecret;
                o.SaveTokens = false; o.CallbackPath = "/signin-google";
                o.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
                o.Events.OnCreatingTicket = async context =>
                {
                    // This JSON came from Google's authenticated user-info backchannel, never browser query claims.
                    var user = context.User;
                    if (!user.TryGetProperty("email_verified", out var verified) || verified.ValueKind != System.Text.Json.JsonValueKind.True
                        || string.IsNullOrWhiteSpace(context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier))
                        || !await context.HttpContext.RequestServices.GetRequiredService<TeamAuthentication>()
                            .ApprovesEmailAsync(context.Principal?.FindFirstValue(ClaimTypes.Email), context.HttpContext.RequestAborted))
                        // GoogleHandler returns a ticket after this event; throwing is required to abort it.
                        throw new AuthenticationFailureException("Google identity is not approved.");
                    context.Identity!.AddClaim(new Claim("radiomanager:approved", "google"));
                    context.Identity.AddClaim(new Claim("radiomanager:expires", DateTimeOffset.UtcNow.AddHours(8).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
                };
                o.Events.OnRemoteFailure = context =>
                {
                    context.HandleResponse(); context.Response.Redirect("/auth/denied"); return Task.CompletedTask;
                };
            });
        builder.Services.AddAuthorization(o =>
        {
            var policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().AddRequirements(new TeamApprovalRequirement()).Build();
            o.AddPolicy(ApprovedPolicy, policy); o.DefaultPolicy = policy; o.FallbackPolicy = policy;
        });
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddScoped<AuthenticationStateProvider, CircuitAuthentication>();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents(o => o.DetailedErrors = false);
        if (settings.LocalStorage is { } local)
        {
            var store = new ManagedAttachmentStore(local.Attachments);
            builder.Services.AddSingleton(store);
            // Keep concrete local registrations for existing callers/tests; the UI and endpoints
            // consume the same instances through contracts in both storage modes.
            builder.Services.AddScoped(_ => new TopicService(local.Connection, store));
            builder.Services.AddScoped<ITopicService>(sp => sp.GetRequiredService<TopicService>());
            builder.Services.AddScoped(_ => new EpisodeService(local.Connection));
            builder.Services.AddScoped<IEpisodeService>(sp => sp.GetRequiredService<EpisodeService>());
            builder.Services.AddScoped(_ => new CompositionService(local.Connection));
            builder.Services.AddScoped<ICompositionService>(sp => sp.GetRequiredService<CompositionService>());
            builder.Services.AddScoped<INewsReportService>(_ => new SqlNewsReportService(local.Connection));
            builder.Services.AddScoped(_ => new ProcessingService(local.Connection));
            builder.Services.AddScoped<IProcessingService>(sp => sp.GetRequiredService<ProcessingService>());
            var vectorServices = VectorServices.OptionalFromEnvironment();
            if (vectorServices is not null) builder.Services.AddSingleton(vectorServices);
            builder.Services.AddScoped(_ => vectorServices?.Retrieval(local.Connection) ?? new HybridSearchService(local.Connection));
            builder.Services.AddScoped<IHybridSearchService>(sp => sp.GetRequiredService<HybridSearchService>());
        }
        builder.Services.AddHostedService<StorageReadiness>();
        var app = builder.Build();
        if (settings.IngressNetworks.Count > 0) CloudHosting.UseIngress(app, settings.IngressNetworks);
        app.Use(async (context, next) =>
        {
            // Direct TLS remains the strict default; only explicit ACA ingress can establish the scheme.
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
        app.MapGet("/auth/denied", () => Results.Content("Access denied. Ask a team member to approve your Google email. <a href='/auth/sign-in'>Sign in</a>", "text/html", statusCode: 403)).AllowAnonymous();
        app.MapPost("/auth/sign-out", async (HttpContext context, IAntiforgery antiforgery) =>
        {
            try { await antiforgery.ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException) { return Results.BadRequest("Invalid form. Reload the page and try again."); }
            await context.SignOutAsync();
            return Results.LocalRedirect("/auth/signed-out");
        }).RequireAuthorization(ApprovedPolicy);
        app.MapGet("/auth/signed-out", () => Results.Content("Signed out. <a href='/auth/sign-in'>Sign in with Google</a>", "text/html")).AllowAnonymous();
        TeamAccessEndpoints.Map(app);
        if (settings.AzureStorage) CloudHosting.MapWebhook(app);
        app.MapGet("/topics/{topicId:guid}/attachments/{attachmentId:guid}", async (Guid topicId, Guid attachmentId, bool? download, ITopicService topics, HttpContext context) =>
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
}
