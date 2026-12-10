using Microsoft.AspNetCore.Http.HttpResults;
using RadioManager.Backend;
using RadioManager.Web.Components;

namespace RadioManager.Web;

internal static class PublicEpisodeEndpoints
{
    internal static void Map(WebApplication app)
    {
        app.MapGet("/episodes", (PublicEpisodeReader reader, CancellationToken ct) => Page(null, reader, ct)).AllowAnonymous();
        app.MapGet("/episodes/{episodeId:guid}", (Guid episodeId, PublicEpisodeReader reader, CancellationToken ct) => Page(episodeId, reader, ct)).AllowAnonymous();
        app.MapGet("/episodes/{episodeId:guid}/report", Report).AllowAnonymous();
        app.MapGet("/episodes/cards.css", (IWebHostEnvironment host) =>
        {
            var css = host.WebRootFileProvider.GetFileInfo("console.css");
            return css.Exists ? Results.Stream(css.CreateReadStream(), "text/css; charset=utf-8") : Results.NotFound();
        }).AllowAnonymous();
    }

    private static async Task<IResult> Page(Guid? episodeId, PublicEpisodeReader reader, CancellationToken ct)
    {
        var view = await reader.OpenAsync(ct);
        var edition = episodeId is Guid id ? await view.EpisodeAsync(id, ct) : await view.CurrentAsync(ct);
        if (edition is null) return Results.NotFound();
        return new RazorComponentResult<PublicEpisodes>(new { Edition = edition, History = await view.HistoryAsync(ct), Current = episodeId is null });
    }

    private static async Task<IResult> Report(Guid episodeId, INewsReportService reports, CancellationToken ct)
    {
        try
        {
            var text = await reports.GenerateAsync(episodeId, ct);
            return text is null ? Results.NoContent() : Results.Text(text, "text/plain; charset=utf-8");
        }
        catch (Exception ex) when (ex is KeyNotFoundException or EpisodeNotAiredException) { return Results.NotFound(); }
        catch (ReportTitlesNeededException) { return Results.Text("The report is not available.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status409Conflict); }
    }
}
