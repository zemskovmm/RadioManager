using System.Text.Json;
using RadioManager.Storage;

namespace RadioManager.Backend;

internal static class InboxOrder
{
    // A read-only projection of the retained Telegram submission also covers existing workspaces.
    private sealed record RetainedSource(string Key, long BotId, long ChatId, long MessageId, long SenderId,
        string InternalUser, Guid? TopicId, string Payload, string PayloadHash);

    internal static async Task<(DateTime? Date, string? Username, TelegramRichText? RichText)> TelegramSubmissionAsync(WorkspaceSnapshot snapshot, CloudTopicRecord topic, CancellationToken ct)
    {
        if (topic.SourceUniqueId is not { } source || !source.StartsWith("telegram:", StringComparison.Ordinal)) return default;
        try
        {
            var origin = await snapshot.GetAsync<CloudTelegramOrigin>(CloudTelegramRecords.OriginKey(source), ct);
            if (origin?.SourceUniqueId != source || !CloudTelegramRecords.IsValidOrigin(origin)) return default;
            var key = FormattableString.Invariant($"telegram-source:{origin.BotId}:{origin.ChatId}:{origin.MessageId}");
            var receipt = await snapshot.GetAsync<RetainedSource>(key, ct);
            if (receipt?.TopicId != topic.Id || receipt.Key != key || receipt.BotId != origin.BotId || receipt.ChatId != origin.ChatId ||
                receipt.MessageId != origin.MessageId || receipt.SenderId != origin.SenderId || receipt.InternalUser != origin.InternalUser || string.IsNullOrEmpty(receipt.Payload) ||
                CloudTelegramRecords.Hash(receipt.Payload) != receipt.PayloadHash) return default;
            using var update = JsonDocument.Parse(receipt.Payload);
            if (update.RootElement.ValueKind != JsonValueKind.Object || !update.RootElement.TryGetProperty("message", out var message) ||
                !HasId(message, "message_id", origin.MessageId) || !message.TryGetProperty("chat", out var chat) ||
                !HasId(chat, "id", origin.ChatId) || !message.TryGetProperty("from", out var from) || !HasId(from, "id", origin.SenderId)) return default;
            // A handle belongs to the verified submitting user, not the chat, forward or access mapping.
            var name = !message.TryGetProperty("sender_chat", out _) && from.TryGetProperty("is_bot", out var bot) && bot.ValueKind == JsonValueKind.False
                && from.TryGetProperty("username", out var handle) && handle.ValueKind == JsonValueKind.String ? handle.GetString() : null;
            DateTime? newsDate = message.TryGetProperty("date", out var date) && date.ValueKind == JsonValueKind.Number && date.TryGetInt64(out var seconds) &&
                seconds > 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : null;
            // CreatedAtUtc dates the worker claim (or an import snapshot), not the news.
            return (newsDate, name, TelegramRichText.FromReceipt(message, topic.OriginalContent));
        }
        catch (JsonException) { return default; } // Unreadable historical evidence must not hide a story.

        static bool HasId(JsonElement obj, string field, long expected) => obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var id) && id == expected;
    }

    internal static void Validate(IEnumerable<Guid> current, Guid[] expected, Guid[] requested)
    {
        if (!current.SequenceEqual(expected) || expected.Length != requested.Length || !expected.ToHashSet().SetEquals(requested))
            throw new EditorialConflictException();
    }
}