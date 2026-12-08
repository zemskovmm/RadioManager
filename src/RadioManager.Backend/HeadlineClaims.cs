using System.Text.Json;
using System.Text.RegularExpressions;

namespace RadioManager.Backend;

// Only deterministic complete sentence/paragraph units can be selected. No arbitrary
// model offsets can cut a qualifier or attribution out of a sentence.
internal sealed record HeadlineClaim(string ClaimId, string SourceId, int Start, int Length, string Text);
internal static class HeadlineClaims
{
    internal static HeadlineClaim[] Create(IReadOnlyList<PreparationSource> sources)
    {
        SourcePassages.Create(sources); // same identity and input bounds as extraction
        var claims = new List<HeadlineClaim>();
        foreach (var source in sources)
        {
            var position = 0;
            foreach (var paragraph in SourcePassages.Parts(source.Text))
            {
                var paragraphStart = source.Text.IndexOf(paragraph, position, StringComparison.Ordinal);
                position = paragraphStart + paragraph.Length;
                Add(paragraphStart, paragraph.Length);
                // A conservative convenience boundary, not general linguistic parsing.
                // Keep abbreviations and dependent continuation together where ambiguous.
                var sentenceStart = 0;
                foreach (Match boundary in Regex.Matches(paragraph, @"[.!?]\s+(?=[A-Z“])"))
                {
                    var end = boundary.Index + 1;
                    if (Regex.IsMatch(paragraph[sentenceStart..end], @"\b(?:Dr|Mr|Mrs|Ms|Prof|St|vs|etc)\.$")) continue;
                    Add(paragraphStart + sentenceStart, end - sentenceStart);
                    sentenceStart = boundary.Index + boundary.Length;
                }
                if (sentenceStart > 0) Add(paragraphStart + sentenceStart, paragraph.Length - sentenceStart);
            }
            void Add(int start, int length)
            {
                if (claims.Any(c => c.SourceId == source.SourceId && c.Start == start && c.Length == length)) return;
                if (claims.Count >= 300) throw new InvalidPreparationException(PreparationDiagnosticCode.ModelInputTooLarge, "headline claim bounds");
                var id = TextPreparationService.Hash(JsonSerializer.Serialize(new { source.SourceId, source.Text, Start = start, Length = length }));
                claims.Add(new(id, source.SourceId, start, length, source.Text.Substring(start, length)));
            }
        }
        return claims.ToArray();
    }
    internal static string Resolve(NewsHeadline headline, IReadOnlyList<HeadlineClaim> table, IReadOnlyList<PreparationSource> sources)
    {
        if (headline.ClaimIds is null || headline.ClaimIds.Length is 0 or > 8 || headline.ClaimIds.Any(string.IsNullOrWhiteSpace)
            || headline.ClaimIds.Distinct(StringComparer.Ordinal).Count() != headline.ClaimIds.Length)
            throw new InvalidPreparationException(PreparationDiagnosticCode.MalformedModelOutput, "headline evidence selection");
        var selected = headline.ClaimIds.Select(id => table.SingleOrDefault(c => c.ClaimId == id)
            ?? throw new InvalidPreparationException(PreparationDiagnosticCode.EvidenceMismatch, "headline claim identity")).ToArray();
        foreach (var claim in selected)
        {
            var source = sources.SingleOrDefault(s => s.SourceId == claim.SourceId);
            if (source is null || claim.Start < 0 || claim.Length <= 0 || claim.Start > source.Text.Length - claim.Length
                || source.Text.Substring(claim.Start, claim.Length) != claim.Text
                || claim.ClaimId != TextPreparationService.Hash(JsonSerializer.Serialize(new { source.SourceId, source.Text, claim.Start, claim.Length })))
                throw new InvalidPreparationException(PreparationDiagnosticCode.EvidenceMismatch, "headline source span");
        }
        return string.Join(" ", selected.Select(c => c.Text));
    }
}
