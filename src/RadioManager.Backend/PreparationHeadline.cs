using System.Text.RegularExpressions;

namespace RadioManager.Backend;

internal static class PreparationHeadline
{
    private const string Labels = @"^(?:unconfirmed(?: lead| submitted note| title| headline)?|headline|verification|final location|inbox|review|duplicates|parsing errors|raw input|(?:ai )?processing|attachment|attached file|original (?:image|voice))\s*(?:[:：]|[.!?]*$)";
    private const string Boilerplate = @"^(?:fyi|heads up|see (?:attached|link)|untitled|no title|image|photo|voice (?:message|note)|video|file)[:.!?]*$";
    // Only metadata after an already complete claim: retain e.g. “according to @reporter”.
    private const string TrailingMetadata = @"(?<=[.!?][""”’]?)(?: +(?:https?://\S+|@[A-Za-z0-9_]+))+$";
    // Recognize detachable background, not all possible qualifications. An unknown
    // continuation (e.g. “Weather permitting.”) stays with the claim, or we abstain.
    private const string Schedule = @"(?:(?:\p{Lu}\p{L}+|The \p{L}+) (?:will meet|meets?)|(?:A further|Another|The next) (?:notice|update|bulletin) (?:is due|will follow)) (?:on )?(?:Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday|tomorrow)";
    private const string Measure = @"(?:costs?|serves?|seats?|holds?|covers?)";
    private const string ReportedMeasure = @"(?:The )?\p{L}+(?: \p{L}+)? (?:said|says?|reported|reports?|estimated|estimates?) (?:that )?it (?:may |might |could |will )?" + Measure +
        @" \p{Sc}?\d[\d,]*(?:\.\d+)?(?: (?:thousand|million|billion))?(?: \p{L}+){0,2}(?:, but (?:that|the) (?:estimate|figure) is (?:not confirmed|unconfirmed))?";
    private const string BackgroundTail = @"(?<=[.!?])(?: +(?:" + Schedule + "|" + ReportedMeasure + @")\.)+$";
    private const string Abbreviation = @"\b(?:\p{L}|Mr|Mrs|Ms|Dr|Prof|St|Mt|Rep|Sen|Gov|Rev|vs|etc|No|Fig|Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sept?|Oct|Nov|Dec)\.$";
    private const RegexOptions CaseInsensitive = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    internal static bool IsNewsTitle(string? value, IReadOnlyList<AttachmentInfo> attachments, bool rejectTrailingMetadata = true) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 500 && !Regex.IsMatch(value, @"[\p{Cc}\p{Zl}\p{Zp}]")
        && !IsMetadata(value.Trim(), attachments) && (!rejectTrailingMetadata || !Regex.IsMatch(value.TrimEnd(), TrailingMetadata, CaseInsensitive))
        && WebSourceService.ExtractLinks(value).Count == 0;

    internal static string? Fallback(Topic topic, IReadOnlyList<PreparationSource> sources, string? submission = null)
    {
        if (!string.IsNullOrEmpty(topic.Title)) return topic.Title;
        // Telegram supplies the receiving bot's validated spans. A different trailing
        // handle can be an actual identity after an abbreviation, not a routing tag.
        var telegram = topic.SourceUniqueId?.StartsWith("telegram:", StringComparison.Ordinal) == true;
        var inputs = new[] { submission ?? topic.OriginalContent }.Concat(sources
            .Where(s => s.SourceId.StartsWith("voice:", StringComparison.Ordinal) || s.SourceId.StartsWith("image:", StringComparison.Ordinal))
            .Select(s => s.Text));
        foreach (var input in inputs)
        {
            var text = Regex.Replace(input, @"^\s*/add_news(?:@[A-Za-z0-9_]+)?(?=\s|$)", "", CaseInsensitive);
            // Standalone tags, files and links are not prose. Join wrapped lines instead
            // of taking the first line and potentially dropping its negation or qualifier.
            var lines = Regex.Split(text, @"\r\n?|[\n\u2028\u2029]").Select(l => Regex.Replace(l, @"\s+", " ").Trim());
            text = string.Join(' ', lines.Where(l => !IsMetadata(l, topic.Attachments)));
            text = Regex.Replace(text, telegram ? @"(?<=[.!?][""”’]?)(?: +https?://\S+)+$" : TrailingMetadata, "", CaseInsensitive);
            var tail = Regex.Match(text, BackgroundTail, RegexOptions.CultureInvariant);
            if (tail.Success)
            {
                var lead = text[..tail.Index];
                // Don't detach a new figure from a lead that is itself about a figure.
                if (!Regex.IsMatch(lead, Abbreviation, CaseInsensitive) &&
                    !(Regex.IsMatch(tail.Value, ReportedMeasure) && Regex.IsMatch(lead, @"\d|\p{Sc}|\b(?:" + Measure + @"|price|capacity|estimate|budget)\b", CaseInsensitive))) text = lead;
            }
            if (text.Length is > 0 and <= 500 && text[^1] is not (',' or ':' or ';' or '…') &&
                text.Count(c => c is '"' or '“' or '”') % 2 == 0 && IsNewsTitle(text, topic.Attachments, rejectTrailingMetadata: !telegram)) return text;
        }
        return null;
    }

    private static bool IsMetadata(string text, IReadOnlyList<AttachmentInfo> attachments) =>
        !Regex.IsMatch(text, @"[\p{L}\p{N}]") || text.StartsWith('/') || Guid.TryParse(text, out _)
        || Regex.IsMatch(text, Labels, CaseInsensitive) || Regex.IsMatch(text, Boilerplate, CaseInsensitive)
        || Regex.IsMatch(text, @"^(?:[@#][\p{L}\p{M}\p{N}_-]+[\s,;.!?]*)+$")
        || Regex.IsMatch(text, @"^(?:[\w+.-]+://\S+|[^\s]+\.[\p{L}][\p{L}\p{N}]{1,15}(?:[/?#]\S*)?)[.!?]*$")
        || attachments.Any(a => text.Equals(a.FileName, StringComparison.OrdinalIgnoreCase));
}
