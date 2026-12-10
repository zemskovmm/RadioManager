using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RadioManager.Backend;

// A bounded reading of the publisher's page. Keep it independently of model candidates so a
// rejected draft can never replace a readable article with the submitter's routing/comment text.
internal sealed record LinkedArticle(string Url, string? Headline, string[] Paragraphs, bool IsProfile)
{
    internal PreparationSource Source => new(Url, string.Join("\n\n", Paragraphs.Prepend(Headline).Where(p => p is not null)));
    internal IEnumerable<SourceEvidence> Evidence => SourcePassages.Parts(Source.Text).Select(p => new SourceEvidence(Url, p));

    internal static LinkedArticle? Read(WebSourceResult page)
    {
        if (page.Outcome != WebFetchOutcome.Success || page.ArticleText is null) return null;
        var headline = PreparationHeadline.IsNewsTitle(page.PageTitle, []) ? page.PageTitle : null;
        var paragraphs = new List<string>();
        var remaining = 8000;
        foreach (var line in page.ArticleText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line == page.PageTitle) continue;
            var prose = Regex.Replace(SourceFidelity.WithoutLinks(line), @"[\s\p{Cc}]+", " ").Trim();
            if (!prose.Any(char.IsLetterOrDigit)) continue;
            var excerpt = Excerpt(prose, Math.Min(2000, remaining));
            paragraphs.Add(excerpt);
            remaining -= excerpt.Length;
            if (remaining < 200 || paragraphs.Count == 12) break;
        }
        return paragraphs.Count == 0 ? null : new(page.OriginalUrl, headline, paragraphs.ToArray(), page.IsProfile);
    }

    private string Lead => Paragraphs.FirstOrDefault(p => p.Length >= 40) ?? Paragraphs[0];
    internal string? FallbackTitle()
    {
        // Without a headline keep a short lead intact; a second sentence can qualify the first.
        var candidate = Headline ?? Lead;
        return PreparationHeadline.IsNewsTitle(candidate, []) && !candidate.EndsWith('…') ? candidate : null;
    }

    internal (string? Title, string Markdown) ForPublication()
    {
        var lead = Lead;
        var title = FallbackTitle();
        var detail = Excerpt(title == lead ? Paragraphs.FirstOrDefault(p => p != lead) ?? lead : lead, 520, sentences: 2);
        // A quotation, not an independently established fact. The presenter HTML-encodes text, and embedded URLs were removed above.
        var attribution = IsProfile ? "The profile describes its work this way" : "The source reports";
        return (title, $"{attribution}: “{detail}”\n\n{Url}");
    }

    private static string Excerpt(string text, int limit, int sentences = int.MaxValue)
    {
        var end = 0;
        foreach (Match match in Regex.Matches(text[..Math.Min(text.Length, limit)], @"[.!?]+[”’\""')]*(?=\s|$)"))
        {
            end = match.Index + match.Length;
            if (--sentences == 0) return text[..end];
        }
        if (text.Length <= limit) return text;
        if (end > 0) return text[..end];
        var space = text.LastIndexOf(' ', limit - 1);
        return text[..(space > 0 ? space : limit - 1)] + "…";
    }
}

internal sealed record PublisherJudgment([property: JsonRequired] bool Supported, [property: JsonRequired] int[] EvidenceIds, [property: JsonRequired] string Reason);
internal sealed record PublisherReview([property: JsonRequired] PublisherJudgment Article, [property: JsonRequired] PublisherJudgment? Headline)
{
    // Bind the exact candidate and reviewer-selected publisher paragraphs before running the normal fidelity checks.
    internal FidelityReview Resolve(string prose, string? title, SourceEvidence[] table)
    {
        if ((title is null) != (Headline is null)) throw new InvalidPreparationException(PreparationDiagnosticCode.MalformedModelOutput, "publisher headline verdict");
        return new(Article is null ? [] : [Bind(Article, prose, "Equivalent")],
            title is null || Headline is null ? [] : [Bind(Headline, title, "Supported")]);

        FidelityPassage Bind(PublisherJudgment judgment, string text, string relation)
        {
            // Invalid paragraph IDs supply no evidence; they cannot become valid by omission.
            // Defer this verdict's rejection to fidelity, independently of the other candidate.
            var ids = judgment.EvidenceIds;
            var quotes = ids is { Length: > 0 } && ids.Length <= table.Length && ids.Distinct().Count() == ids.Length
                && ids.All(i => i >= 1 && i <= table.Length) ? ids.Select(i => table[i - 1]).ToArray() : [];
            return new(text, quotes, judgment.Supported ? relation : "Unsupported", judgment.Reason);
        }
    }
}
