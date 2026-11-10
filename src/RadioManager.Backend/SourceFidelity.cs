using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace RadioManager.Backend;

public sealed record SourceEvidence([property: JsonRequired] string SourceId, [property: JsonRequired] string Quote);
internal sealed record PreparationSource(string SourceId, string Text);

// Provenance and invariant checks complement a separate evidence-bearing semantic review.
internal static partial class SourceFidelity
{
    internal static string WithoutLinks(string text)
    {
        foreach (var link in WebSourceService.ExtractLinks(text)) text = text.Replace(link, "", StringComparison.Ordinal);
        return text;
    }
    internal static string[] Tokens(string text) => Lexemes().Matches(text).Select(m => m.Value.ToLowerInvariant()).ToArray();
    internal static void Extraction(ExtractedNews news, IReadOnlyList<PreparationSource> sources)
    {
        if (news.Evidence is null || news.Evidence.Length != news.Facts.Length || news.Evidence.Any(e => e is null)) Fail("evidence count");
        var coverage = sources.ToDictionary(s => s.SourceId, _ => new List<string>());
        for (var i = 0; i < news.Facts.Length; i++)
        {
            var e = news.Evidence![i];
            var source = sources.SingleOrDefault(s => s.SourceId == e.SourceId);
            if (source is null || string.IsNullOrWhiteSpace(e.Quote) || !CompletePassage(source.Text, e.Quote)
                || e.Quote != news.Facts[i] || Tokens(e.Quote).Length == 0) Fail("source evidence, passage boundary, or fact correspondence");
            coverage[e.SourceId].Add(e.Quote);
        }
        // No loss of key facts, attribution or uncertainty through extraction. Evidence is ordered per body.
        foreach (var source in sources)
            if (Prose(source.Text) != Prose(string.Join(" ", coverage[source.SourceId]))) Fail("ordered source coverage");
        if (!news.Facts.Contains(news.Meaning, StringComparer.Ordinal)) Fail("meaning does not equal a fact");
        if (news.Uncertainties.Any(u => !news.Facts.Contains(u, StringComparer.Ordinal))) Fail("uncertainty does not equal a fact");
    }
    private static bool CompletePassage(string body, string quote)
    {
        var start = body.IndexOf(quote, StringComparison.Ordinal);
        var end = start + quote.Length;
        return SourcePassages.Parts(body).Contains(quote, StringComparer.Ordinal) || start >= 0 && (start == 0 || body[..start].TrimEnd().EndsWith('.'))
            && (end == body.Length || quote.TrimEnd().EndsWith('.'));
    }
    internal static void Headline(string selectedClaim, string title)
    {
        // Preliminary factual guard; actual entailment is assessed against source evidence later.
        Guard(selectedClaim, title, headline: true);
    }
    internal static void Article(ExtractedNews news, string markdown)
    {
        Guard(string.Join(" ", news.Facts), WithoutLinks(markdown), headline: false);
        if (WebSourceService.ExtractLinks(markdown).Any(l => !news.References.Contains(l, StringComparer.Ordinal))) Fail();
    }
    internal static void Review(FidelityReview review, IReadOnlyList<PreparationSource> sources, string article, string? title)
    {
        if (review.Article is null || review.Headline is null || review.Article.Length is 0 or > 100
            || review.Headline.Length != (title is null ? 0 : 1)) Fail();
        var coverage = sources.ToDictionary(s => s.SourceId, _ => new List<string>());
        foreach (var passage in review.Article!) Validate(passage, "Equivalent", false);
        // Evidence must account for every acquired source, not merely support one convenient sentence.
        foreach (var source in sources)
            if (Prose(source.Text) != Prose(string.Join(" ", coverage[source.SourceId]))) Fail();
        if (Prose(WithoutLinks(article)) != Prose(string.Join(" ", review.Article.Select(p => p.Text)))) Fail();
        foreach (var passage in review.Headline!) Validate(passage, "Supported", true);
        if (title is not null && review.Headline[0].Text != title) Fail();

        void Validate(FidelityPassage passage, string relation, bool headline)
        {
            if (passage is null || string.IsNullOrWhiteSpace(passage.Text) || passage.Text.Length > 32000
                || passage.Relation != relation || string.IsNullOrWhiteSpace(passage.Reason) || passage.Reason.Length is < 20 or > 4000
                || passage.Evidence is null || passage.Evidence.Length is 0 or > 100) Fail();
            foreach (var evidence in passage.Evidence!)
            {
                if (evidence is null) Fail();
                var source = sources.SingleOrDefault(s => s.SourceId == evidence!.SourceId);
                if (source is null || string.IsNullOrWhiteSpace(evidence!.Quote) || !(headline ? HeadlineClaims.Create(sources).Any(c => c.SourceId == evidence.SourceId && c.Text == evidence.Quote) : CompletePassage(source.Text, evidence.Quote))) Fail();
                if (!headline) coverage[evidence.SourceId].Add(evidence.Quote);
            }
            Guard(string.Join(" ", passage.Evidence.Select(e => e.Quote)), passage.Text, headline);
        }
    }
    private static string Prose(string text) => Regex.Replace(text.Trim(), @"\s+", " ");
    // These checks establish specific invariants, never general semantic equivalence. The independent
    // reviewer must explain the remaining edits and can require intervention despite passing them.
    private static void Guard(string source, string result, bool headline, bool local = true)
    {
        // Expand negative contractions for the invariant check, without rewriting published prose.
        string[] GuardTokens(string text) => Tokens(text).SelectMany(t => t.Replace('’', '\'') switch {
            "can't" => new[] { "can", "not" }, "won't" => new[] { "will", "not" },
            var n when n.EndsWith("n't", StringComparison.Ordinal) => new[] { n[..^3], "not" },
            _ => new[] { t }
        }).ToArray();
        var from = GuardTokens(source); var to = GuardTokens(result);
        var numbers = from.Where(t => t.Any(char.IsDigit) || t is "$" or "€" or "£" or "%").ToArray();
        var changed = to.Where(t => t.Any(char.IsDigit) || t is "$" or "€" or "£" or "%").ToArray();
        if (headline ? changed.Any(t => changed.Count(x => x == t) > numbers.Count(x => x == t)) : !numbers.SequenceEqual(changed)) Fail();
        if (headline)
        {
            string Event(string token) => token switch {
                "opened" or "opens" or "opening" => "open", "closed" or "closes" or "closing" => "close", _ => token
            };
            var sourceEvents = from.Select(Event).ToArray(); var titleEvents = to.Select(Event).ToArray();
            foreach (var (positive, negative) in new[] { ("open", "close"), ("approved", "rejected"), ("increased", "decreased") })
                if (sourceEvents.Contains(positive) && titleEvents.Contains(negative) || sourceEvents.Contains(negative) && titleEvents.Contains(positive)) Fail("headline event reversal");
            // If a number is retained its stated scale cannot silently change or disappear.
            var scales = new[] { "thousand", "million", "billion", "trillion", "percent" };
            for (var i = 0; i < to.Length; i++)
                if (to[i].Any(char.IsDigit))
                {
                    var positions = Enumerable.Range(0, from.Length).Where(n => from[n] == to[i]);
                    if (!positions.Any(n => n + 1 >= from.Length || !scales.Contains(from[n + 1])
                        || i + 1 < to.Length && to[i + 1] == from[n + 1])) Fail("headline numeric scale");
                }
        }
        string Normalize(string t) => t switch { "says" => "say", "officals" => "officials", "councel" => "council", "aims" => "aim", "goals" => "goal", "benefits" => "benefit", _ => t };
        var protectedWords = new HashSet<string>(StringComparer.Ordinal) {
            "not", "no", "never", "without", "may", "might", "could", "will", "would", "should", "must", "can", "possibly", "probably", "allegedly", "reportedly", "unconfirmed", "estimated", "estimate", "approximately", "around",
            "say", "said", "according", "officials", "council", "researchers", "proved",
            "usd", "eur", "gbp", "us", "american", "dollar", "dollars", "pound", "pounds", "euro", "euros", "sterling", "yen", "billion", "million", "thousand",
            "aim", "goal", "purpose", "benefit", "motivation", "enhance", "improve", "provide", "construction", "building", "funding" };
        var left = from.Select(Normalize).Where(protectedWords.Contains).ToArray();
        var right = to.Select(Normalize).Where(protectedWords.Contains).ToArray();
        if (!headline && !left.SequenceEqual(right)) Fail();
        if (headline && right.Any(t => right.Count(x => x == t) > left.Count(x => x == t))) Fail();
        if (headline && local && left.Where(t => t is "say" or "said" or "according" or "officials" or "council" or "researchers" or "proved")
            .Any(t => !right.Contains(t))) Fail();
        // Qualification is checked locally against the actual headline evidence, allowing
        // unrelated details to be omitted by selecting a narrower complete source passage.
        var qualifiers = new HashSet<string>(StringComparer.Ordinal) {
            "may", "might", "could", "not", "no", "never", "without", "unconfirmed", "possibly", "probably",
            "allegedly", "reportedly", "estimated", "estimate", "approximately", "around" };
        if (headline && local && left.Where(qualifiers.Contains).Any(t => !right.Contains(t))) Fail();
    }
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Fail(string reason = "fidelity") => throw new InvalidPreparationException(reason);
    [GeneratedRegex(@"[\p{L}\p{M}]+(?:['’][\p{L}\p{M}]+)*['’]?|\d+(?:[.,]\d+)*|[^\p{L}\p{M}\d\s.,]", RegexOptions.CultureInvariant)]
    private static partial Regex Lexemes();
}
