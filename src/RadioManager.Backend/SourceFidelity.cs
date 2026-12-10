using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace RadioManager.Backend;

public sealed record SourceEvidence([property: JsonRequired] string SourceId, [property: JsonRequired] string Quote);
internal sealed record PreparationSource(string SourceId, string Text);

// Provenance and invariant checks complement a separate evidence-bearing semantic review.
internal static partial class SourceFidelity
{
    private const PreparationDiagnosticCode Mismatch = PreparationDiagnosticCode.EvidenceMismatch;
    private const PreparationDiagnosticCode Malformed = PreparationDiagnosticCode.MalformedModelOutput;
    internal const int MaxSummaryProse = 1200;
    internal static string WithoutLinks(string text)
    {
        foreach (var link in WebSourceService.ExtractLinks(text)) text = text.Replace(link, "", StringComparison.Ordinal);
        return text;
    }
    internal static string[] Tokens(string text) => Lexemes().Matches(text).Select(m => m.Value.ToLowerInvariant()).ToArray();
    internal static void Extraction(ExtractedNews news, IReadOnlyList<PreparationSource> sources)
    {
        if (news.Evidence is null || news.Evidence.Length != news.Facts.Length || news.Evidence.Any(e => e is null)) Fail(Mismatch, "evidence count");
        var coverage = sources.ToDictionary(s => s.SourceId, _ => new List<string>());
        for (var i = 0; i < news.Facts.Length; i++)
        {
            var e = news.Evidence![i];
            var source = sources.SingleOrDefault(s => s.SourceId == e.SourceId);
            if (source is null || string.IsNullOrWhiteSpace(e.Quote) || !CompletePassage(source.Text, e.Quote)
                || e.Quote != news.Facts[i] || Tokens(e.Quote).Length == 0) Fail(Mismatch, "source evidence, passage boundary, or fact correspondence");
            coverage[e.SourceId].Add(e.Quote);
        }
        // No loss of key facts, attribution or uncertainty through extraction. Evidence is ordered per body.
        foreach (var source in sources)
            if (Prose(source.Text) != Prose(string.Join(" ", coverage[source.SourceId]))) Fail(Mismatch, "ordered source coverage");
        if (!news.Facts.Contains(news.Meaning, StringComparer.Ordinal)) Fail(Mismatch, "meaning does not equal a fact");
        if (news.Uncertainties.Any(u => !news.Facts.Contains(u, StringComparer.Ordinal))) Fail(Mismatch, "uncertainty does not equal a fact");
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
    internal static string SummaryProse(string markdown, bool allowCitationLinks = false)
    {
        // Hosted search citations are immutable display metadata. Exclude their safe link
        // syntax from prose assessment while preserving the complete original on publication.
        var text = allowCitationLinks ? Regex.Replace(markdown, @"(?<!!)\[[^\[\]<>\r\n]*\]\(https?://[^\s()<>]+\)", "", RegexOptions.IgnoreCase) : markdown;
        return WithoutLinks(text).Trim();
    }
    internal static void Summary(string markdown, bool allowCitationLinks = false)
    {
        var prose = SummaryProse(markdown, allowCitationLinks);
        var endings = Regex.Matches(prose, @"[.!?]+[”’\""'*_~`)}]*(?:\s|$)");
        var trailingStart = endings.Count == 0 ? 0 : endings[^1].Index + endings[^1].Length;
        // Final prose need not end in punctuation; empty citation parentheses are not a sentence.
        var sentences = endings.Count + (prose[trailingStart..].Any(char.IsLetterOrDigit) ? 1 : 0);
        if (prose.Length is 0 or > MaxSummaryProse || prose.IndexOfAny(['[', ']', '<', '>']) >= 0
            || Regex.IsMatch(prose, @"^\s*(?:#|[-*]\s|\d+[.)]\s)", RegexOptions.Multiline)
            || sentences > 2) Fail(Malformed, "bounded two-sentence summary");
    }
    internal static void Article(ExtractedNews news, string markdown, bool summary = false)
    {
        Guard(string.Join(" ", news.Facts), WithoutLinks(markdown), headline: false, summary);
        if (WebSourceService.ExtractLinks(markdown).Any(l => !news.References.Contains(l, StringComparer.Ordinal))) Fail(Mismatch);
    }
    internal static void Review(FidelityReview review, IReadOnlyList<PreparationSource> sources, string article, string? title,
        bool summary = false, Action<FidelityPassage>? verifiedTitle = null)
    {
        var coverage = sources.ToDictionary(s => s.SourceId, _ => new List<string>());
        // Check the two candidates independently. Only the exact title with a complete,
        // affirmative review can survive a later article rejection. The whole envelope
        // must still parse, and a rejected review is never cached as an approval.
        if (review.Headline is null || review.Headline.Length != (title is null ? 0 : 1)) Fail(Malformed);
        if (title is not null)
        {
            var passage = review.Headline[0];
            ReviewTitle(passage, title, sources);
            verifiedTitle?.Invoke(passage);
        }
        if (review.Article is null || review.Article.Length is 0 or > 100) Fail(Malformed);
        foreach (var passage in review.Article)
        {
            ValidatePassage(passage, sources, headline: false, summary);
            foreach (var evidence in passage.Evidence) coverage[evidence.SourceId].Add(evidence.Quote);
        }
        // Evidence must account for every acquired source, not merely support one convenient sentence.
        if (!summary) foreach (var source in sources)
            if (Prose(source.Text) != Prose(string.Join(" ", coverage[source.SourceId]))) Fail(Mismatch);
        if (Prose(summary ? SummaryProse(article, allowCitationLinks: true) : WithoutLinks(article)) != Prose(string.Join(" ", review.Article.Select(p => p.Text)))) Fail(Mismatch);

    }

    internal static void ReviewTitle(FidelityPassage passage, string title, IReadOnlyList<PreparationSource> sources)
    {
        if (passage is null || string.IsNullOrWhiteSpace(passage.Text)) Fail(Malformed);
        if (passage.Text != title) Fail(Mismatch);
        ValidatePassage(passage, sources, headline: true);
    }

    private static void ValidatePassage(FidelityPassage passage, IReadOnlyList<PreparationSource> sources, bool headline, bool summary = false)
    {
        var relation = headline ? "Supported" : "Equivalent";
        if (passage is null || string.IsNullOrWhiteSpace(passage.Text) || passage.Text.Length > 32000
            || string.IsNullOrWhiteSpace(passage.Reason) || passage.Reason.Length is < 20 or > 4000
            || (passage.Relation != relation && passage.Relation is not ("Unsupported" or "Uncertain"))) Fail(Malformed);
        if (passage.Relation != relation) Fail(headline ? PreparationDiagnosticCode.UnsupportedTitle : PreparationDiagnosticCode.UnsupportedArticle);
        if (passage.Evidence is null || passage.Evidence.Length is 0 or > 100) Fail(Mismatch);
        var claims = headline ? HeadlineClaims.Create(sources) : [];
        foreach (var evidence in passage.Evidence)
        {
            if (evidence is null) Fail(Mismatch);
            var source = sources.SingleOrDefault(s => s.SourceId == evidence.SourceId);
            if (source is null || string.IsNullOrWhiteSpace(evidence.Quote) || !(headline ? claims.Any(c => c.SourceId == evidence.SourceId && c.Text == evidence.Quote) : CompletePassage(source.Text, evidence.Quote))) Fail(Mismatch);
        }
        Guard(string.Join(" ", passage.Evidence.Select(e => e.Quote)), passage.Text, headline, summary);
    }
    private static string Prose(string text) => Regex.Replace(text.Trim(), @"\s+", " ");
    // These checks establish specific invariants, never general semantic equivalence. The independent
    // reviewer must explain the remaining edits and can require intervention despite passing them.
    private static void Guard(string source, string result, bool headline, bool summary = false)
    {
        var from = Tokens(source); var to = Tokens(result);
        var unsupported = headline ? PreparationDiagnosticCode.UnsupportedTitle : PreparationDiagnosticCode.UnsupportedArticle;
        var numbers = from.Where(t => t.Any(char.IsDigit) || (headline && t == "%")).ToArray();
        var changed = to.Where(t => t.Any(char.IsDigit) || (headline && t == "%")).ToArray();
        if (headline || summary ? changed.Any(t => changed.Count(x => x == t) > numbers.Count(x => x == t)) : !numbers.SequenceEqual(changed)) Fail(unsupported);
        if (headline)
        {
            // If a number is retained its stated scale cannot silently change or disappear.
            var scales = new[] { "thousand", "million", "billion", "trillion", "percent" };
            for (var i = 0; i < to.Length; i++)
                if (to[i].Any(char.IsDigit))
                {
                    var positions = Enumerable.Range(0, from.Length).Where(n => from[n] == to[i]);
                    string Scale(string[] tokens, int index) => index + 1 < tokens.Length && scales.Contains(tokens[index + 1]) ? tokens[index + 1] : "";
                    if (!positions.Any(n => Scale(from, n) == Scale(to, i))) Fail(unsupported, "headline numeric scale");
                }
            // Currency symbols express units, not a national currency. Keep explicit
            // national/code specificity and currency family changes mechanically bounded.
            string Currency(string token) => token switch {
                "$" or "dollar" or "dollars" => "dollar",
                "€" or "euro" or "euros" => "euro",
                "£" or "pound" or "pounds" => "pound", _ => token
            };
            var currencyWords = new[] { "dollar", "euro", "pound", "yen", "sterling", "usd", "eur", "gbp", "cad", "aud", "nzd", "us", "american", "canadian", "australian", "british" };
            var sourceCurrency = from.Select(Currency).ToArray();
            if (to.Select(Currency).Where(currencyWords.Contains).Any(t => !sourceCurrency.Contains(t))) Fail(unsupported, "headline currency specificity");
            // Attribution, uncertain modality and other qualifications apply to claims,
            // not every word in a supporting paragraph. The mandatory independent
            // candidate-dependent review decides their semantic preservation.
            return;
        }
        // Only mechanically comparable quantities and explicit units are invariants here.
        // Attribution, polarity, modality, purpose and lexical changes belong to the mandatory
        // independent semantic review; a word sequence cannot establish their meaning.
        string Unit(string token) => token switch {
            "percent" or "%" => "%", "kilometres" or "kilometers" or "kilometre" or "kilometer" or "km" => "km",
            "metres" or "meters" or "metre" or "meter" => "m", "kilograms" or "kilogram" or "kg" => "kg",
            "grams" or "gram" or "g" => "g", "miles" or "mile" => "mile",
            "hours" or "hour" => "hour", "minutes" or "minute" => "minute",
            "seconds" or "second" => "second", "litres" or "liters" or "litre" or "liter" => "litre", _ => token };
        var units = new HashSet<string> { "thousand", "million", "billion", "trillion", "%", "km", "m", "kg", "g", "mile", "hour", "minute", "second", "litre" };
        string[] Measures(string[] tokens) => Enumerable.Range(0, tokens.Length).Where(i => tokens[i].Any(char.IsDigit))
            .Select(i => tokens[i] + ":" + string.Join(":", tokens.Skip(i + 1).Select(Unit).TakeWhile(units.Contains))).ToArray();
        if (summary ? Measures(to).Except(Measures(from)).Any() : !Measures(from).SequenceEqual(Measures(to))) Fail(unsupported, "article quantity scale or unit");
        string ArticleCurrency(string token) => token switch {
            "$" or "dollar" or "dollars" => "dollar", "€" or "euro" or "euros" => "euro",
            "£" or "pound" or "pounds" => "pound", _ => token };
        var currencies = new HashSet<string> { "dollar", "euro", "pound", "yen", "sterling", "usd", "eur", "gbp", "cad", "aud", "nzd" };
        var specificity = new HashSet<string> { "us", "american", "canadian", "australian", "british" };
        string[] CurrencyUnits(string[] tokens) => tokens.Select(ArticleCurrency).Where(currencies.Contains).ToArray();
        // National qualifiers are relevant only with a currency; 'new library' is ordinary prose.
        string[] Specificity(string[] tokens) => tokens.Any(t => currencies.Contains(ArticleCurrency(t)))
            ? tokens.Where(t => specificity.Contains(t)).ToArray() : [];
        if (summary ? CurrencyUnits(to).Except(CurrencyUnits(from)).Any() || Specificity(to).Except(Specificity(from)).Any()
            : !CurrencyUnits(from).SequenceEqual(CurrencyUnits(to)) || !Specificity(from).SequenceEqual(Specificity(to)))
            Fail(unsupported, "article currency specificity");
    }
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Fail(PreparationDiagnosticCode code, string reason = "fidelity") => throw new InvalidPreparationException(code, reason);
    [GeneratedRegex(@"[\p{L}\p{M}]+(?:['’][\p{L}\p{M}]+)*['’]?|\d+(?:[.,]\d+)*|[^\p{L}\p{M}\d\s.,]", RegexOptions.CultureInvariant)]
    private static partial Regex Lexemes();
}
