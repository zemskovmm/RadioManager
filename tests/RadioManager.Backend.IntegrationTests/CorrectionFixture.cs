using System.Text.Json;
using RadioManager.Backend;

static class CorrectionFixture
{
    internal const string CorrectionOriginal = "The town councel say the new bridge open on Monday. It may carry 300 cars a day, but that estimate is unconfirmed.";
    internal const string CorrectionExpected = "The town council says the new bridge opens on Monday. It may carry 300 cars a day, but that estimate is unconfirmed.";
    internal static bool HasExpectedCorrection(string article)
    {
        var prose = System.Text.RegularExpressions.Regex.Replace(article.Trim(), @"\s+", " ");
        return prose == CorrectionExpected || prose == CorrectionExpected.Replace("bridge opens", "bridge will open", StringComparison.Ordinal);
    }
    internal static ControlledModel LibraryModel() => new() { Override = (step, data) => {
        using var doc = JsonDocument.Parse(data);
        const string opening = "The fictional town of Alderwick opened a library on Tuesday.";
        if (step == "Headline")
        {
            var claim = doc.RootElement.GetProperty("ClaimTable").Deserialize<HeadlineClaim[]>()!.Single(c => c.Text == opening);
            return JsonSerializer.Serialize(new NewsHeadline("Alderwick opens library", [claim.ClaimId]));
        }
        if (step != "Fidelity") return null;
        var review = ControlledModel.Verification(doc.RootElement);
        return JsonSerializer.Serialize(review with { Headline = [new("Alderwick opens library", [new("submission", opening)], "Supported",
            "The cited opening sentence supports this shortened opening headline; separate cost and service estimates are omitted.")] });
    } };
    internal static ControlledModel CorrectionModel() => new() { Override = (step, _) => step == "Editorial"
        ? JsonSerializer.Serialize(new NewsArticle(CorrectionExpected)) : null };
}
