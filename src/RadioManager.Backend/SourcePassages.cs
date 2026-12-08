using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RadioManager.Backend;

internal sealed record SourcePassage(string PassageId, string SourceId, string Text);
internal sealed record PassageSelection([property: JsonRequired] string PassageId, [property: JsonRequired] bool ExpressedUncertainty);

// Deterministic source slices, never model-authored evidence. Boundaries are editorial units,
// not assertions about linguistic meaning: abbreviations can be kept together by paragraph.
internal static class SourcePassages
{
    internal const string Contract = "evidence-reviewed-edit-v9-semantic-article";
    internal static SourcePassage[] Create(IReadOnlyList<PreparationSource> sources)
    {
        if (sources.Select(s => s.SourceId).Distinct(StringComparer.Ordinal).Count() != sources.Count)
            throw new InvalidPreparationException("duplicate source identity");
        var result = new List<SourcePassage>();
        foreach (var source in sources)
        {
            if (source.Text.Length > 64000) throw new InvalidPreparationException(PreparationDiagnosticCode.ModelInputTooLarge, "source bounds");
            if (source.Text.Contains('\0')) throw new InvalidPreparationException("invalid source text");
            foreach (var text in Parts(source.Text))
            {
                if (text.Length > 4000 || result.Count == 100) throw new InvalidPreparationException(PreparationDiagnosticCode.ModelInputTooLarge, "passage bounds");
                var id = TextPreparationService.Hash(System.Text.Json.JsonSerializer.Serialize(new { source.SourceId, source.Text, Position = result.Count }));
                result.Add(new(id, source.SourceId, text));
            }
        }
        return result.ToArray();
    }
    internal static IEnumerable<string> Parts(string text)
    {
        // Keep paragraph text intact. A bounded paragraph is a complete passage even when it
        // includes multiple sentences, URLs, abbreviations, quotations or Unicode punctuation.
        // Blank lines delimit paragraphs; no sentence heuristic can sever attribution or qualifiers.
        foreach (var paragraph in Regex.Split(text, @"(?:\r?\n)[\t ]*(?:\r?\n)+"))
            if (!string.IsNullOrWhiteSpace(paragraph)) yield return paragraph.Trim();
    }
}

// Deliberately conservative cues, not a complete linguistic classifier or a truth test.
internal static class ExpressedUncertainty
{
    internal static bool IsUncertain(string text, bool annotation) => annotation || Cue.IsMatch(text);
    private static readonly Regex Cue = new(
        @"\b(?:may|might|could|perhaps|possibly|possible|uncertain|unconfirmed|unverified|allegedly|reportedly)\b|\bnot\s+(?:yet\s+)?confirmed\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
