using System.Text;
using System.Text.Json;

namespace RadioManager.Backend;

// Telegram sends visible words and hidden destinations separately. Bind them before passing a
// citation to the Markdown readers. The immutable wire payload remains the authority for its spans.
public static class TelegramSubmissionText
{
    public static string Original(JsonElement message) => TelegramRichText.Read(message).Markup;
}

internal sealed class TelegramRichText(string text, TelegramRichText.Link[] links, string[] withheld)
{
    internal sealed record Link(int Offset, int Length, string Url);
    internal string Text => text;
    internal Link[] Links => links;
    internal string[] Withheld => withheld;
    internal string Markup { get; } = Render(text, links);

    private static string Render(string text, Link[] links)
    {
        if (links.Length == 0) return text;
        var result = new StringBuilder(text.Length);
        var start = 0;
        foreach (var link in links)
        {
            var label = text.Substring(link.Offset, link.Length).Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]");
            result.Append(text, start, link.Offset - start).Append('[').Append(label).Append("](<").Append(link.Url).Append(">)");
            start = link.Offset + link.Length;
        }
        return result.Append(text, start, text.Length - start).ToString();
    }

    internal static TelegramRichText? FromReceipt(JsonElement message, string original)
    {
        var rich = Read(message);
        if (original == rich.Markup) return rich;
        if (rich.Links.Length == 0 && rich.Withheld.Length == 0) return null;
        // Only recognize the exact predecessor envelope. Never apply offsets from an old receipt
        // to an edited original, nor remove URL-looking lines that the sender actually wrote.
        var legacy = new StringBuilder(rich.Text);
        foreach (var field in new[] { "entities", "caption_entities" })
            foreach (var entity in Entities(message, field))
                if (String(entity, "type") == "text_link" && String(entity, "url") is string url) legacy.Append('\n').Append(url);
        return original == legacy.ToString() ? rich : null;
    }

    internal static TelegramRichText Read(JsonElement message)
    {
        var body = String(message, "text");
        var field = body is null ? "caption_entities" : "entities";
        body ??= String(message, "caption") ?? "";
        var unbound = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<(int Offset, int Length, string? Url)>();
        foreach (var name in new[] { "entities", "caption_entities" })
        {
            foreach (var entity in Entities(message, name))
            {
                var type = String(entity, "type");
                // Formatting such as bold may surround a link. Two click targets, or a link
                // inside a code span, do not prove which destination the sender attached.
                if (type is not ("text_link" or "url" or "mention" or "text_mention" or "email" or "phone_number" or "bot_command" or "code" or "pre")) continue;
                var url = type == "text_link" ? String(entity, "url") : null;
                if (name != field || !Int(entity, "offset", out var offset) || !Int(entity, "length", out var length) ||
                    offset < 0 || length <= 0 || offset > body.Length - length || char.IsLowSurrogate(body[offset]) ||
                    offset + length < body.Length && char.IsLowSurrogate(body[offset + length]))
                { if (url is not null) unbound.Add(url); continue; }
                candidates.Add((offset, length, url));
            }
        }
        var ordered = candidates.OrderBy(l => l.Offset).ToArray();
        var bound = new List<Link>();
        var previousEnd = 0;
        for (var i = 0; i < ordered.Length; i++)
        {
            var link = ordered[i];
            var end = link.Offset + link.Length;
            if (link.Url is string url)
            {
                var label = body.AsSpan(link.Offset, link.Length);
                if (link.Offset < previousEnd || i + 1 < ordered.Length && ordered[i + 1].Offset < end || label.IsWhiteSpace() || label.ContainsAny('\r', '\n') ||
                    url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or '\\' or '"' or '`') ||
                    !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !uri.IsWellFormedOriginalString())
                    unbound.Add(url);
                else bound.Add(new(link.Offset, link.Length, url));
            }
            previousEnd = Math.Max(previousEnd, end);
        }
        return new(body, bound.ToArray(), unbound.ToArray());
    }

    private static IEnumerable<JsonElement> Entities(JsonElement message, string name) =>
        message.TryGetProperty(name, out var entities) && entities.ValueKind == JsonValueKind.Array ? entities.EnumerateArray() : [];
    private static string? String(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool Int(JsonElement obj, string name, out int result)
    {
        result = 0;
        return obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out result);
    }
}