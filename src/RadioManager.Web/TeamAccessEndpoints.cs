using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.HttpResults;
using RadioManager.Backend;
using RadioManager.Web.Components.Pages;

namespace RadioManager.Web;

internal static class TeamAccessEndpoints
{
    internal const string Path = "/settings/team-access";

    internal static void Map(WebApplication app)
    {
        app.MapGet(Path, (HttpContext context, IAntiforgery antiforgery, ITeamAccessStore store) =>
            Render(context, antiforgery, store, changed: context.Request.Query["updated"] == "1"))
            .RequireAuthorization(WebHostSetup.ApprovedPolicy);
        app.MapPost(Path, Change).RequireAuthorization(WebHostSetup.ApprovedPolicy);
    }

    private static async Task<IResult> Change(HttpContext context, IAntiforgery antiforgery, ITeamAccessStore store)
    {
        var actor = TeamAuthentication.SessionEmail(context.User);
        if (actor is null) return Results.Forbid();
        if (!context.Request.HasFormContentType) return Results.BadRequest("A form is required.");
        try { await antiforgery.ValidateRequestAsync(context); }
        catch (AntiforgeryValidationException) { return Results.BadRequest("Invalid form. Reload the page and try again."); }

        var ct = context.RequestAborted;
        var form = await context.Request.ReadFormAsync(ct);
        var channel = form["channel"].ToString();
        var identifier = form["identifier"].ToString();
        var operation = form["operation"].ToString();
        var internalName = form.TryGetValue("internalName", out var value) ? value.ToString() : null;
        if (operation is not ("grant" or "revoke") || form["identifier"].Count != 1 || value.Count > 1)
            return Results.BadRequest("Invalid team access form.");

        try
        {
            // The store rechecks this authenticated actor as part of the write, not just at HTTP admission.
            await store.ChangeAsync(actor, channel, identifier, internalName, operation == "grant", ct);
        }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
        catch (ArgumentException)
        {
            return await Render(context, antiforgery, store, error: "Check the email address, or the Telegram user ID and internal name, and try again.", status: 400);
        }
        catch (InvalidOperationException)
        {
            return await Render(context, antiforgery, store, error: "Change not confirmed. At least one web member must remain. To rename a Telegram user, revoke their current access before granting it again.", status: 409);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return Unavailable(context);
        }
        if (channel == "web" && operation == "revoke" && string.Equals(actor, identifier, StringComparison.OrdinalIgnoreCase))
        {
            await context.SignOutAsync();
            return Results.LocalRedirect("/auth/signed-out");
        }
        return Results.LocalRedirect(Path + "?updated=1");
    }

    private static async Task<IResult> Render(HttpContext context, IAntiforgery antiforgery, ITeamAccessStore store,
        bool changed = false, string? error = null, int status = 200)
    {
        var actor = TeamAuthentication.SessionEmail(context.User);
        if (actor is null) return Results.Forbid();
        TeamAccess access;
        try { access = await store.ReadAsync(context.RequestAborted); }
        catch (Exception) when (!context.RequestAborted.IsCancellationRequested) { return Unavailable(context); }
        if (!access.Approves(actor)) return Results.Forbid();
        var tokens = antiforgery.GetAndStoreTokens(context);
        return new RazorComponentResult<TeamAccessPage>(new
        {
            Access = access, Actor = actor, TokenName = tokens.FormFieldName, Token = tokens.RequestToken,
            Changed = changed, Error = error
        }) { StatusCode = status };
    }

    private static IResult Unavailable(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.RequestServices.GetRequiredService<ILogger<TeamAccessPage>>().LogWarning("Team access could not be confirmed.");
        return Results.Text("Team access is temporarily unavailable. Reload the page to check the current access before trying again.", statusCode: 503);
    }
}
