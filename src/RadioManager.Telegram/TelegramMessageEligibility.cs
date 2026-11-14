using System.Text.Json;

namespace RadioManager.Telegram;

/// <summary>The deterministic group-mention gate, independent of transport and inference.</summary>
public static class TelegramMessageEligibility
{
    // Telegram entity offsets/lengths and .NET strings both use UTF-16 code units.
    // This is the existing TelegramIntake gate: it does not authorize a sender or handle callbacks.
    public static bool IgnoreGroupMessage(JsonElement message, long botId, string username)
    {
        if (!message.TryGetProperty("chat", out var chat) || Text(chat, "type") is not ("group" or "supergroup")) return false;
        if (username is null) return true;
        foreach (var (field, entityField) in new[] { ("text", "entities"), ("caption", "caption_entities") })
        {
            if (Text(message, field) is not { } text) continue;
            var end = 0; while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
            if (text[..end].Equals("/add_news@" + username, StringComparison.OrdinalIgnoreCase)) return false;
            if (!message.TryGetProperty(entityField, out var entities) || entities.ValueKind != JsonValueKind.Array) continue;
            foreach (var entity in entities.EnumerateArray())
            {
                if (entity.ValueKind != JsonValueKind.Object ||
                    !entity.TryGetProperty("offset", out var offsetValue) || offsetValue.ValueKind != JsonValueKind.Number || !offsetValue.TryGetInt32(out var offset) ||
                    !entity.TryGetProperty("length", out var lengthValue) || lengthValue.ValueKind != JsonValueKind.Number || !lengthValue.TryGetInt32(out var length) ||
                    offset < 0 || length <= 0 || offset > text.Length || length > text.Length - offset) continue;
                if (Text(entity, "type") == "mention" && text.AsSpan(offset, length).Equals(("@" + username).AsSpan(), StringComparison.OrdinalIgnoreCase)) return false;
                if (Text(entity, "type") == "text_mention" && entity.TryGetProperty("user", out var mentioned) && mentioned.ValueKind == JsonValueKind.Object &&
                    mentioned.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var mentionedBotId) && mentionedBotId == botId) return false;
            }
        }
        return true;
    }

    private static string? Text(JsonElement element, string field) => element.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
