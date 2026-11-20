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
            if (TelegramMessageEligibility.IgnoreGroupMessage(message, BotId, options.Username))
            { await CompleteSourceAsync(source, "ignored-group-message", stop); return "ignored-group-message"; }
            if (!await access.IsCurrentAsync(source.SenderId, source.InternalUser, stop)) { await CompleteSourceAsync(source, "routing-unauthorized", stop); return "routing-unauthorized"; }
            var text = Text(message, "text") ?? Text(message, "caption") ?? "";
            var explicitNews = Explicit(text);
            if (!explicitNews && source.Route is null)
            {
                string route;
                // A previous process may have finished inference without recording its result. Never charge again.
                if (source.ModelWorkStarted is not null) route = "ambiguous";
                else
                {
                    var derived = HasMedia(message) ? await MeaningAsync(source, update, stop) : null;
                    if (HasMedia(message) && !await access.IsCurrentAsync(source.SenderId, source.InternalUser, stop)) { await CompleteSourceAsync(source, "routing-unauthorized", stop); return "routing-unauthorized"; }
                    if (HasMedia(message) && derived is null || string.IsNullOrWhiteSpace(text) && !HasMedia(message) || text.Length > 16384 ||
                        message.TryGetProperty("forward_origin", out var origin) && origin.GetRawText().Length > 4096) route = "ambiguous";
                    else
                    {
                        source = await ChangeSourceAsync(source, r => r with { ModelWorkStarted = "classifier" }, stop);
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop); deadline.CancelAfter(TimeSpan.FromSeconds(30));
                        try
                        {
                            route = await classifier.Classify(JsonSerializer.Serialize(new { Text = text,
                                Attribution = message.TryGetProperty("forward_origin", out var attribution) ? attribution.GetRawText() : null,
                                DerivedMedia = derived, HasImage = message.TryGetProperty("photo", out _), HasVoice = message.TryGetProperty("voice", out _) }), deadline.Token).WaitAsync(deadline.Token);
                            if (route is not ("news" or "query" or "ambiguous")) throw new TelegramFailure("classifier-contract-rejected");
                        }
                        catch (OperationCanceledException) { throw; }
                        catch
                        {
                            source = await ChangeSourceAsync(source, r => r with { ModelWorkStarted = null }, stop);
                            throw new TelegramFailure("classifier-unavailable");
                        }
                    }
                }
                source = await ChangeSourceAsync(source, r => r with { Route = route, ModelWorkStarted = null }, stop);
            }
            if (source.TopicId is not null) { await CompleteSourceAsync(source, "persisted", stop); return "persisted"; }
            if (source.Route == "query") return await AnswerQueryAsync(source, update, stop);
            if (source.Decision == "declined") { await ReleaseMediaAsync(source, stop); await CompleteSourceAsync(source, "clarification-declined", stop); return "clarification-declined"; }
            if (explicitNews || source.Route == "news" || source.Decision == "confirmed")
            {
                var end = 0; while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
                if (string.IsNullOrWhiteSpace(explicitNews ? text[end..] : text) && !HasMedia(message))
                { await CompleteSourceAsync(source, "empty-submission", stop); return "empty-submission"; }
                return await CreateTopicAsync(source, update, stop);
            }
            var snapshot = await workspace.ReadAsync(stop);
            if (source.CreatedAtUtc.AddHours(24) < snapshot.UtcNowLowerBound)
            { await ReleaseMediaAsync(source, stop); await CompleteSourceAsync(source, "clarification-expired", stop); return "clarification-expired"; }
            await AddSourceDeliveryAsync(source, "clarification", $"Is message {source.MessageId} a news submission?", source.Token, stop);
            await CompleteSourceAsync(source, "clarification-pending", stop); return "clarification-pending";
        }
        catch (OperationCanceledException)
        {
            // Durable Started + claim survive an interrupted model. Reconciliation will not rerun it.
            throw;
        }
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
                        ? row with { State = "Done", Outcome = "attachment-rejected", Owner = null, LeaseUntilUtc = null, RetryAtUtc = null }
                        : row with { State = "Pending", Owner = null, LeaseUntilUtc = null,
                            RetryAtUtc = tx.UtcNow.AddSeconds(error is TelegramFailure f ? f.DelaySeconds : 5) };
                    tx.Set(row.Key, row); CloudTelegramRecovery.SignalSource(tx, row); return true;
                }, persist.Token);
            }
            catch (WorkspaceLeaseExpiredException) { }
            throw;
        }
    }
    private async Task<string> AnswerQueryAsync(CloudTelegramSource source, JsonElement update, CancellationToken ct)
    {
        var message = update.GetProperty("message");
        if (source.QueryRequest is null)
        {
            if (source.ModelWorkStarted is not null)
            { await CompleteSourceAsync(source, "query-uncertain", ct); return "query-uncertain"; }
            var derived = HasMedia(message) ? await MeaningAsync(source, update, ct) : null;
            if (HasMedia(message) && derived is null) throw new TelegramFailure("query-media-unavailable");
            if (!await access.IsCurrentAsync(source.SenderId, source.InternalUser, ct)) { await CompleteSourceAsync(source, "query-unauthorized", ct); return "query-unauthorized"; }
            source = await ChangeSourceAsync(source, r => r with { ModelWorkStarted = "query" }, ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(30));
            RadioQuery request;
            try
            {
                request = await queryInterpreter.Interpret(JsonSerializer.Serialize(new { Text = Text(message, "text") ?? Text(message, "caption") ?? "", DerivedMedia = derived }), deadline.Token).WaitAsync(deadline.Token);
                request = RadioQuery.Parse(request.ToJson());
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                await ChangeSourceAsync(source, r => r with { ModelWorkStarted = null }, ct);
                throw new TelegramFailure("query-interpreter-unavailable");
            }
            source = await ChangeSourceAsync(source, r => r with { QueryRequest = request.ToJson(), ModelWorkStarted = null }, ct);
        }
        await ReleaseMediaAsync(source, ct);
        if (!await access.IsCurrentAsync(source.SenderId, source.InternalUser, ct)) { await CompleteSourceAsync(source, "query-unauthorized", ct); return "query-unauthorized"; }
        if (source.Answer is null)
        {
            var answer = await queries.AnswerAsync(RadioQuery.Parse(source.QueryRequest!), ct);
            source = await ChangeSourceAsync(source, r => r with { Answer = answer }, ct);
        }
        await AddSourceDeliveryAsync(source, "query", source.Answer!, null, ct);
        await CompleteSourceAsync(source, "query-pending", ct); return "query-pending";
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
        var sourceId = $"telegram:{source.ChatId}:{source.MessageId}";
        // The prepared source, verified original references, origin and editorial creation are one commit.
        // No inference, download, or Telegram send occurs under this gate.
        await CloudTelegramIntakeCommit.CommitAsync(workspace, original, attribution, sourceId, originals?.Originals ?? [],
            new(sourceId, BotId, source.ChatId, source.MessageId, source.SenderId, source.InternalUser),
            async (tx, token) =>
            {
                var current = await tx.GetAsync<CloudTelegramSource>(source.Key, token) ?? throw new InvalidDataException("Missing source.");
                if (current.State != "Working" || current.Owner != source.Owner || current.LeaseUntilUtc is not DateTime until || until <= tx.UtcNowLowerBound) throw new WorkspaceLeaseExpiredException();
                await tx.FenceAsync(until, token);
                if (!await access.IsCurrentAsync(source.SenderId, source.InternalUser, token)) throw new TelegramFailure("routing-unauthorized", permanent: true);
            },
            async (tx, topic, token) =>
            {
                var current = (await tx.GetAsync<CloudTelegramSource>(source.Key, token))!;
                var completed = current with { TopicId = topic.Id, State = "Done", Outcome = "persisted", Owner = null, LeaseUntilUtc = null, RetryAtUtc = null };
                tx.Set(source.Key, completed); CloudTelegramRecovery.SignalSource(tx, completed);
                if (originals is not null) tx.Set(MediaKey(source), originals with { Available = false });
            }, ct);
        return "persisted";
    }
}
