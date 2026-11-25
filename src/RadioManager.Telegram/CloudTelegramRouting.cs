using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Storage;

namespace RadioManager.Telegram;

public sealed partial class CloudTelegramRuntime
{
    private async Task<string> ProcessSourceAsync(CloudTelegramSource source, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct); lifetime.CancelAfter(TimeSpan.FromMinutes(9));
        var stop = lifetime.Token;
        try
        {
            if (CloudTelegramRecords.Hash(source.Payload) != source.PayloadHash) throw new TelegramFailure("source-integrity-rejected", permanent: true);
            using var document = JsonDocument.Parse(source.Payload); var update = document.RootElement; var message = update.GetProperty("message");
            if (!TelegramAccess.TrySender(message, out var sender) || !TryMessageIdentity(message, out var chat, out var messageId) ||
                source.BotId != BotId || source.Key != SourceKey(chat, messageId) || source.SenderId != sender || source.ChatId != chat || source.MessageId != messageId)
                throw new TelegramFailure("source-integrity-rejected", permanent: true);
            if (TelegramMessageEligibility.IgnoreGroupMessage(message, BotId, options.Username))
            { await CompleteSourceAsync(source, "ignored-group-message", stop); return "ignored-group-message"; }
            if (!await access.IsCurrentAsync(source.SenderId, source.InternalUser, stop)) { await CompleteSourceAsync(source, "routing-unauthorized", stop); return "routing-unauthorized"; }
            var text = Text(message, "text") ?? Text(message, "caption") ?? "";
            var explicitNews = Explicit(text);
            var outcome = source.TopicId is not null ? "persisted" : LegacyOutcome(source, explicitNews);
            var start = 0;
            if (explicitNews) while (start < text.Length && !char.IsWhiteSpace(text[start])) start++;
            if (outcome is null && text.AsSpan(start).IsWhiteSpace() && !HasMedia(message))
                outcome = "empty-submission";
            if (outcome is null) return await CreateTopicAsync(source, update, stop);
            await CompleteSourceAsync(source, outcome, stop);
            return outcome;
        }
        catch (OperationCanceledException) { throw; }
        catch (WorkspaceLeaseExpiredException) { throw; }
        catch (Exception error)
        {
            using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await workspace.MutateAsync(async (tx, token) =>
                {
                    var row = await tx.GetAsync<CloudTelegramSource>(source.Key, token);
                    if (row is not { State: "Working", LeaseUntilUtc: DateTime until } || row.Owner != source.Owner || until <= tx.UtcNowLowerBound)
                        throw new WorkspaceLeaseExpiredException();
                    await tx.FenceAsync(until, token);
                    row = error is TelegramFailure { Permanent: true }
                        ? row with { State = "Done", Outcome = error.Message == "routing-unauthorized" ? "routing-unauthorized" : "attachment-rejected",
                            Owner = null, LeaseUntilUtc = null, RetryAtUtc = null }
                        : row with { State = "Pending", Owner = null, LeaseUntilUtc = null,
                            RetryAtUtc = tx.UtcNow.AddSeconds(error is TelegramFailure f ? f.DelaySeconds : 5) };
                    tx.Set(row.Key, row); CloudTelegramRecovery.SignalSource(tx, row); return true;
                }, persist.Token);
            }
            catch (WorkspaceLeaseExpiredException) { }
            throw;
        }
    }
    private static string? LegacyOutcome(CloudTelegramSource source, bool explicitNews)
    {
        if (source.Outcome is { } previous) return previous;
        if (source.Decision == "declined") return "clarification-declined";
        if (source.Route == "query" || source.QueryRequest is not null || source.Answer is not null || source.ModelWorkStarted == "query")
            return "query-retired";
        if (source.Decision == "confirmed" || source.Route == "news") return null;
        if (source.Route == "ambiguous" || source.Decision is not null || source.ModelWorkStarted is not null || !source.DirectSubmission && !explicitNews)
            return "clarification-retired";
        return null;
    }
    private async Task<string> CreateTopicAsync(CloudTelegramSource source, JsonElement update, CancellationToken ct)
    {
        var message = update.GetProperty("message"); var chat = message.GetProperty("chat"); var sender = message.GetProperty("from");
        var original = Text(message, "text") ?? Text(message, "caption") ?? "";
        foreach (var field in new[] { "entities", "caption_entities" })
            if (message.TryGetProperty(field, out var entities) && entities.ValueKind == JsonValueKind.Array)
                foreach (var entity in entities.EnumerateArray())
                    if (Text(entity, "type") == "text_link" && Text(entity, "url") is { } url) original += "\n" + url;
        var attribution = $"Telegram sender {Text(sender, "first_name")} {Text(sender, "last_name")} (id {source.SenderId}; internal user {source.InternalUser}); {Text(chat, "type")} chat {Text(chat, "title")} (id {source.ChatId}); message {source.MessageId}";
        if (message.TryGetProperty("forward_origin", out var forwarded)) attribution += "; forwarded context: " + forwarded.GetRawText();
        var originals = HasMedia(message) ? await StageAsync(source, update, ct) : null;
        if (originals is { Available: false }) throw new TelegramFailure("media-original-unavailable", permanent: true);
        var sourceId = FormattableString.Invariant($"telegram:{source.ChatId}:{source.MessageId}");
        var addressing = TelegramMessageEligibility.HeadlineAddressing(message, BotId, options.Username, original);
        // The prepared source, verified original references, origin and editorial creation are one commit.
        // No inference, download, or Telegram send occurs under this gate.
        await CloudTelegramIntakeCommit.CommitAsync(workspace, original, attribution, sourceId, originals?.Originals ?? [],
            new(sourceId, BotId, source.ChatId, source.MessageId, source.SenderId, source.InternalUser),
            async (tx, token) =>
            {
                await RequireOwnerAsync(tx, source, token);
                if (originals is not null)
                {
                    var retained = await tx.GetAsync<CloudTelegramMediaRecord>(MediaKey(source), token);
                    if (retained is not { Available: true } || retained.SourceHash != source.PayloadHash ||
                        retained.CreatedAtUtc.AddHours(24) <= tx.UtcNowLowerBound || !retained.Originals.SequenceEqual(originals.Originals))
                        throw new TelegramFailure("media-original-unavailable", permanent: true);
                }
            },
            async (tx, topic, created, token) =>
            {
                var completed = source with { TopicId = topic.Id, State = "Done", Outcome = "persisted", Owner = null, LeaseUntilUtc = null, RetryAtUtc = null };
                tx.Set(source.Key, completed); CloudTelegramRecovery.SignalSource(tx, completed);
                if (originals is not null) tx.Set(MediaKey(source), originals with { Available = false });
                if (created && source.DirectSubmission)
                {
                    if (addressing is not null) tx.Set(SubmissionAddressing.Key(topic.Id), addressing);
                    var id = CloudTelegramRecords.AcceptedId(BotId, source.ChatId, source.MessageId);
                    var key = CloudTelegramRecords.DeliveryKey(BotId, id);
                    if (await tx.GetAsync<CloudTelegramDelivery>(key, token) is not null)
                        throw new InvalidDataException("Acceptance receipt already exists for a new Topic.");
                    var receipt = new CloudTelegramDelivery(id, BotId, "accepted", source.ChatId, source.SenderId, source.InternalUser,
                        TelegramSubmission.Accepted, null, tx.UtcNow) { SourceUniqueId = sourceId };
                    tx.Set(key, receipt);
                    await CloudTelegramRecovery.SignalSendAsync(tx, receipt, await tx.GetAsync<CloudTelegramPacing>(PacingKey, token), token);
                }
            }, ct);
        return "persisted";
    }
}
