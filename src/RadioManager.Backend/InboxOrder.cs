using System.Text.Json;
using RadioManager.Storage;

namespace RadioManager.Backend;

internal static class InboxOrder
{
    // A read-only projection of the retained Telegram submission also covers existing workspaces.
    private sealed record SourceDate(Guid? TopicId, string Payload, DateTime CreatedAtUtc);

    internal static async Task<DateTime?> TelegramDateAsync(WorkspaceSnapshot snapshot, CloudTopicRecord topic, CancellationToken ct)
    {
        if (topic.SourceUniqueId is not { } source || !source.StartsWith("telegram:", StringComparison.Ordinal)) return null;
        var origin = await snapshot.GetAsync<CloudTelegramOrigin>(CloudTelegramRecords.OriginKey(source), ct);
        if (origin?.SourceUniqueId != source || !CloudTelegramRecords.IsValidOrigin(origin)) return null;
        var key = FormattableString.Invariant($"telegram-source:{origin.BotId}:{origin.ChatId}:{origin.MessageId}");
        var receipt = await snapshot.GetAsync<SourceDate>(key, ct);
        if (receipt?.TopicId != topic.Id) return null;
        if (!string.IsNullOrEmpty(receipt.Payload))
        {
            try
            {
                using var update = JsonDocument.Parse(receipt.Payload);
                if (update.RootElement.ValueKind == JsonValueKind.Object && update.RootElement.TryGetProperty("message", out var message)
                    && message.ValueKind == JsonValueKind.Object && message.TryGetProperty("date", out var date)
                    && date.ValueKind == JsonValueKind.Number && date.TryGetInt64(out var seconds)
                    && seconds > 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                    return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
            }
            catch (JsonException) { /* A missing or unreadable historical date must not hide a story. */ }
        }
        return receipt.CreatedAtUtc == default ? null : receipt.CreatedAtUtc;
    }

    internal static void Validate(IEnumerable<Guid> current, Guid[] expected, Guid[] requested)
    {
        if (!current.SequenceEqual(expected) || expected.Length != requested.Length || !expected.ToHashSet().SetEquals(requested))
            throw new EditorialConflictException();
    }
}