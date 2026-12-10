using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RadioManager.Backend;

public readonly record struct AddressSpan(int Offset, int Length);

// Telegram identifies the recipient before the Topic exists. Carry only the positions that
// address it, not a second editable copy of the story or authority to send a reply.
public sealed record SubmissionAddressing(string OriginalHash, AddressSpan[] Spans)
{
    public bool HasAmbiguousAddress { get; init; }
    // Both direct Telegram readers copy the caption and assign image.jpg to the photo;
    // neither appends a separately named image. Older receipts did not record this fact.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoPhotoFilenameAppended { get; init; }
    public static string Key(Guid topicId) => "submission-addressing:" + topicId.ToString("D");
    public static SubmissionAddressing Capture(string original, AddressSpan[] spans) => new(Hash(original), spans);

    public string WithoutAddress(string original) => WithoutAddress(original, out _);

    public string WithoutAddress(string original, out bool safeForFallback) =>
        Remove(original, RemovalSpans(original, null, out safeForFallback));

    // Both current intake and old receipts must distinguish an addressee from a story participant.
    // The entity's identity has already been verified; none of this decides whether to admit it.
    public static int LeadingRoutingLength(ReadOnlySpan<char> entity, ReadOnlySpan<char> after, out bool ambiguous)
    {
        ambiguous = false;
        var delimiter = !after.IsEmpty && after[0] is ',' or ':';
        var story = (delimiter ? after[1..] : after).TrimStart();
        var explicitAddress = entity.StartsWith("/") || delimiter && after[0] == ':';
        if (!explicitAddress && Regex.IsMatch(story, LeadingReference, IgnoreCase)) return 0;
        if (!explicitAddress && PossibleAppositive(after, out var clearSubject)) { ambiguous = !clearSubject; return 0; }
        if (explicitAddress || story.IsEmpty || story[0] != '@' && after.Length != story.Length &&
            (char.IsUpper(story[0]) || Regex.IsMatch(story, @"^(?:according to|the|an?|we|they|it)\b|^\p{L}+ (?:may|will|might|could)\b", IgnoreCase)))
            return entity.Length + (delimiter ? 1 : 0);
        ambiguous = true;
        return 0;
    }

    // Resolve against visible wire words once, before rich labels are masked. Only a verified
    // receipt can supply an alternate original: the predecessor hashed its appended URL envelope.
    internal IReadOnlyList<AddressSpan> RemovalSpans(string text, string? verifiedOriginal, out bool safeForFallback)
    {
        safeForFallback = true;
        if (OriginalHash != Hash(text) && (verifiedOriginal is null || OriginalHash != Hash(verifiedOriginal))) return [];
        safeForFallback = !HasAmbiguousAddress;
        if (Spans is not { Length: > 0 }) return [];
        var removals = new List<AddressSpan>(Spans.Length);
        var previousEnd = 0;
        foreach (var (offset, length) in Spans)
        {
            if (offset < previousEnd || length <= 0 || length > text.Length - offset || char.IsLowSurrogate(text[offset]) ||
                offset + length < text.Length && char.IsLowSurrogate(text[offset + length])) { safeForFallback = false; return []; }
            var start = offset;
            var end = offset + length;
            // Drop the separator belonging to a leading/trailing address, not whitespace at
            // the opposite end of the story. CRLF is one separator, not two characters of prose.
            if (text.AsSpan(0, offset).IsWhiteSpace())
            {
                // Older intake stored the entity AND comma even when the name was the subject.
                if (length > 1 && text[end - 1] == ',' &&
                    LeadingRoutingLength(text.AsSpan(offset, length - 1), text.AsSpan(end - 1), out var ambiguous) == 0)
                {
                    safeForFallback &= !ambiguous;
                    previousEnd = end;
                    continue;
                }
                start = 0;
                removals.Clear();
                if (end < text.Length && char.IsWhiteSpace(text[end])) end += text.AsSpan(end).StartsWith("\r\n") ? 2 : 1;
            }
            else if (end == text.Length && start > previousEnd && char.IsWhiteSpace(text[start - 1]))
            {
                start--;
                if (text[start] == '\n' && start > previousEnd && text[start - 1] == '\r') start--;
            }
            removals.Add(new(start, end - start));
            previousEnd = end;
        }
        return removals;
    }

    internal static string Remove(string text, IReadOnlyList<AddressSpan> removals)
    {
        if (removals.Count == 0) return text;
        var result = new StringBuilder(text.Length);
        var start = 0;
        foreach (var (offset, length) in removals)
        {
            result.Append(text, start, offset - start);
            start = offset + length;
        }
        return result.Append(text, start, text.Length - start).ToString();
    }

    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string ReferenceVerbs = "said|says|reported|reports|announced|denied|confirmed|is|was|has";
    private const string LeadingReference = @"^(?:(?:" + ReferenceVerbs + @")\b|(?:(?:and|or)\s+)?@[\p{L}\p{N}_]+\s+(?:are|were)\b)";
    private const string AppositiveVerb = @"\b(?:" + ReferenceVerbs + @"|announces|denies|confirms|can|could|may|might|will|would|should|are|were|have|had|does|did)\b";

    private static bool PossibleAppositive(ReadOnlySpan<char> after, out bool clearSubject)
    {
        clearSubject = false;
        if (!after.StartsWith(",")) return false;
        var rest = after[1..];
        var comma = rest.IndexOfAny(",.;:!?\r\n");
        if (comma < 0 || rest[comma] != ',' || rest[(comma + 1)..].IsWhiteSpace()) return false;

        // A name or description between the commas renames the subject. A clause
        // ("the ferry may reopen" or "the ferry reopened") can precede a reporting tag instead.
        var phrase = rest[..comma].Trim();
        if (phrase.IsEmpty || Regex.IsMatch(phrase, AppositiveVerb, IgnoreCase) || Regex.IsMatch(phrase, @"\b\p{Ll}{2,}ed\z")) return false;
        var description = Regex.IsMatch(phrase, @"^(?:an?|the|our|their|its)\s+\S", IgnoreCase)
            || Regex.IsMatch(phrase, @"^\p{Lu}\S*(?:[ \t]+(?:\p{Lu}\S*|of|the|and|in|at|for))*\z");
        var predicate = Regex.IsMatch(rest[(comma + 1)..], @"^[ \t]*" + AppositiveVerb, IgnoreCase);
        // A plausible subject with unfamiliar wording is not proof of routing. Keep the
        // words without manufacturing a fallback headline when only one side is recognizable.
        clearSubject = description && predicate;
        return description || predicate;
    }

    private static string Hash(string original) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original)));
}
