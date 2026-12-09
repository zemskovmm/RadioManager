using System.Text.Json;
using System.Text.RegularExpressions;
using RadioManager.Backend;

namespace RadioManager.Telegram;

/// <summary>The deterministic group-mention gate, independent of transport and inference.</summary>
public static class TelegramMessageEligibility
{
    // Telegram entity offsets/lengths and .NET strings both use UTF-16 code units.
    // Shared admission gate: it does not authorize a sender or handle callbacks.
    public static bool IgnoreGroupMessage(JsonElement message, long botId, string username)
    {
        if (!message.TryGetProperty("chat", out var chat) || Text(chat, "type") is not ("group" or "supergroup")) return false;
        if (username is null) return true;
        return !Addresses(message, "text", botId, username).Any() && !Addresses(message, "caption", botId, username).Any();
    }

    internal static SubmissionAddressing? HeadlineAddressing(JsonElement message, long botId, string? username, string original)
    {
        var photo = message.TryGetProperty("photo", out _);
        if (username is null) return photo ? SubmissionAddressing.Capture(original, []) with { NoPhotoFilenameAppended = true } : null;
        var field = Text(message, "text") is null ? "caption" : "text";
        var text = Text(message, field) ?? "";
        var routing = new List<AddressSpan>();
        var ambiguous = false;
        foreach (var span in Addresses(message, field, botId, username).Distinct().OrderBy(s => s.Offset))
        {
            var before = text.AsSpan(0, span.Offset).TrimEnd();
            var after = text.AsSpan(span.Offset + span.Length);
            if (before.IsEmpty)
            {
                var delimiter = !after.IsEmpty && after[0] is (',' or ':');
                var story = (delimiter ? after[1..] : after).TrimStart();
                var explicitAddress = text[span.Offset] == '/' || delimiter && after[0] == ':';
                if (!explicitAddress && Regex.IsMatch(story, LeadingReference, IgnoreCase)) continue;
                if (explicitAddress || story.IsEmpty || story[0] != '@' && after.Length != story.Length &&
                    (char.IsUpper(story[0]) || Regex.IsMatch(story, @"^(?:according to|the|an?|we|they|it)\b|^\p{L}+ (?:may|will|might|could)\b", IgnoreCase)))
                    routing.Add(span with { Length = span.Length + (delimiter ? 1 : 0) });
                else ambiguous = true;
            }
            // Never remove a grammatical reference (e.g. “according to @name”). Where the
            // entity could be either an addressee or part of the story, leave it for reviewed
            // preparation; an offline fallback must not guess or publish a dangling fragment.
            else if (after.Trim().TrimEnd(".!?".AsSpan()).IsEmpty)
            {
                var separated = before[^1] is ',' or ';' or '—' or '–';
                var lead = separated ? before[..^1].TrimEnd() : before;
                if (ReferencedIdentity(lead) || Regex.IsMatch(before, AccountListEnd, IgnoreCase)) continue;
                var start = separated ? lead.Length : span.Offset;
                if (Regex.IsMatch(lead, @"[.!?][""”’]?\z", IgnoreCase)) routing.Add(new(start, text.Length - start));
                else if (Regex.IsMatch(lead, CompleteEnding, IgnoreCase)) routing.Add(new(start, span.Offset + span.Length - start));
                else ambiguous = true;
            }
            else if (!ReferencedIdentity(before)) ambiguous = true;
        }
        return routing.Count == 0 && !ambiguous && !photo ? null : SubmissionAddressing.Capture(original, routing.ToArray())
            with { HasAmbiguousAddress = ambiguous, NoPhotoFilenameAppended = photo };
    }

    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Honorific = @"\b(?:Dr|Mr|Mrs|Ms|Prof|Rep|Sen)\.\z";
    private const string Account = @"@[\p{L}\p{N}_]+";
    private const string LeadingReference = @"^(?:(?:said|says|reported|reports|announced|denied|confirmed|is|was|has)\b|(?:(?:and|or)\s+)?" + Account + @"\s+(?:are|were)\b)";
    private const string AccountListEnd = Account + @"(?:\s*[,;—–]|\s*,?\s+(?:and|or))\z";
    private const string CompleteEnding = @"\b(?:(?:remain|stay)(?:s|ed)?|is|are|was|were|be) (?:open|closed|delayed|ready|available|unchanged)\z|(?<!@)\b(?:Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday|today|tomorrow|yesterday)\z";
    private static bool ReferencedIdentity(ReadOnlySpan<char> before) => Regex.IsMatch(before.ToString(), Honorific +
        @"|\b(?:to|from|by|via|with|for|of|at|as|about|against|named|called|asked|contacted|interviewed|credited|thanked|consulted)\z", IgnoreCase);

    private static IEnumerable<AddressSpan> Addresses(JsonElement message, string field, long botId, string username)
    {
        if (Text(message, field) is not string text) yield break;
        var end = 0; while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        if (text[..end].Equals("/add_news@" + username, StringComparison.OrdinalIgnoreCase)) yield return new(0, end);
        if (!message.TryGetProperty(field == "text" ? "entities" : "caption_entities", out var entities) || entities.ValueKind != JsonValueKind.Array) yield break;
        foreach (var entity in entities.EnumerateArray())
        {
            if (entity.ValueKind != JsonValueKind.Object ||
                !entity.TryGetProperty("offset", out var offsetValue) || offsetValue.ValueKind != JsonValueKind.Number || !offsetValue.TryGetInt32(out var offset) ||
                !entity.TryGetProperty("length", out var lengthValue) || lengthValue.ValueKind != JsonValueKind.Number || !lengthValue.TryGetInt32(out var length) ||
                offset < 0 || length <= 0 || length > text.Length - offset || char.IsLowSurrogate(text[offset]) ||
                offset + length < text.Length && char.IsLowSurrogate(text[offset + length])) continue;
            if (Text(entity, "type") == "mention" && text.AsSpan(offset, length).Equals("@" + username, StringComparison.OrdinalIgnoreCase) ||
                Text(entity, "type") == "text_mention" && entity.TryGetProperty("user", out var mentioned) && mentioned.ValueKind == JsonValueKind.Object &&
                mentioned.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var mentionedBotId) && mentionedBotId == botId)
                yield return new(offset, length);
        }
    }

    private static string? Text(JsonElement element, string field) => element.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
