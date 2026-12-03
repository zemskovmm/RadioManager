using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Storage;

namespace RadioManager.Telegram;

public sealed record CloudTelegramMappingGap(string Table, long Ordinal, string Code, string SourceArchiveKey);
public sealed record CloudTelegramMigratedUpdateMetadata(long BotId, long UpdateId, string? Outcome, string? InternalUser,
    Guid? TopicId, int Attempts, DateTime? RetryAtUtc);
// Polling is retired, not replayed. Keep the acknowledged cursor typed, without creating a webhook wake.
public sealed record CloudTelegramMigratedPollCursor(long BotId, long NextOffset);
public sealed record CloudTelegramMigratedQuerySnapshot(string SourceKey, string RequestJson, string? AnswerText, DateTime? SnapshotAtUtc);

/// <summary>
/// Offline, schema-specific MySQL conversion. It has no configuration discovery or external clients.
/// Use a fresh instance per migration. Incompatible rows retain their exact SQL archive, gain a typed
/// mapping gap, and deliberately receive NO conversion receipt: the migration activation gate stays shut.
/// </summary>
public sealed class CloudTelegramMigration : ICloudMySqlOperationalConverter
{
    public IReadOnlyList<CloudTelegramMappingGap> Gaps { get; private set; } = [];
    public async Task ConvertAsync(CloudLegacySnapshot source, CloudMigrationSink destination, CancellationToken ct)
    {
        var conversion = new Conversion(source, destination, ct);
        await conversion.RunAsync(); Gaps = conversion.Gaps.AsReadOnly();
    }
    private readonly record struct Identity(long Bot, long Chat, long Message)
    {
        public string SourceKey => FormattableString.Invariant($"telegram-source:{Bot}:{Chat}:{Message}");
        public string SourceId => FormattableString.Invariant($"telegram:{Chat}:{Message}");
        public string MediaKey => FormattableString.Invariant($"telegram-media:{Bot}:{Chat}:{Message}");
    }
    private sealed class MappingException(string code) : Exception(code) { public string Code { get; } = code; }
    private sealed class Conversion(CloudLegacySnapshot source, CloudMigrationSink sink, CancellationToken ct)
    {
        private static readonly HashSet<string> Tables = new(StringComparer.Ordinal)
        {
            "TelegramPollState", "TelegramUpdates", "TelegramOrigins", "TelegramCompletionDelivery", "TelegramNotificationState",
            "TelegramReviewActions", "TelegramRouting", "TelegramClarificationActions", "TelegramQueries", "TelegramRoutingMedia",
            "TelegramSubmissionReceipts"
        };
        private readonly Dictionary<Identity, CloudLegacyRow> routing = [];
        private readonly Dictionary<Identity, CloudLegacyRow> queries = [];
        private readonly Dictionary<Identity, CloudTelegramSource> sources = [];
        private readonly Dictionary<Identity, (bool Pending, string? Terminal, long Update)> updateStates = [];
        private readonly Dictionary<Identity, long> fallbackUpdates = [];
        private readonly Dictionary<string, Guid> topicSources = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, string?> topics = [];
        private readonly Dictionary<string, (CloudLegacyRow Row, CloudTelegramOrigin Origin)> origins = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, CloudLegacyRow> completions = [];
        private readonly HashSet<Guid> existingCompletionDeliveries = [];
        private readonly Dictionary<string, CloudTelegramDelivery> accepted = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, (string Token, long Revision)> reviewContexts = [];
        private readonly Dictionary<long, CloudTelegramPacing> pacing = [];
        private readonly Dictionary<string, CloudTelegramDelivery> deliveries = new(StringComparer.Ordinal);
        private readonly Dictionary<(long Bot, string Query, string Hash), Identity> callbackSources = [];
        private readonly List<(CloudLegacyRow Row, string[] Keys)> receipts = [];
        private readonly HashSet<string> failedRows = new(StringComparer.Ordinal);
        public List<CloudTelegramMappingGap> Gaps { get; } = [];

        public async Task RunAsync()
        {
            // All enumeration, verification and byte staging precedes destination publication. No workspace
            // mutation callback, 15-second commit lease, source write, model call or Telegram call occurs here.
            await Each("Topics", row =>
            {
                var id = row.Id("Id"); var sourceId = row.Text("SourceUniqueId"); topics.Add(id, sourceId);
                if (sourceId is not null) topicSources.Add(sourceId, id);
                return Task.CompletedTask;
            });
            await Each("ProcessingCompletions", row => { completions.Add(row.Id("AttemptId"), row); return Task.CompletedTask; });
            await Each("TelegramReviewContexts", row =>
            {
                reviewContexts.Add(row.Id("AttemptId"), (row.Required("CallbackToken"), row.Number("TopicRevision")));
                return Task.CompletedTask;
            });
            await Each("TelegramNotificationState", async row =>
            {
                var bot = Bot(row); var record = new CloudTelegramPacing(row.OptionalTime("NotBefore") ?? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc));
                pacing.Add(bot, record); var key = "telegram-pacing:" + N(bot);
                await sink.SetAsync(key, record, ct); Receipt(row, key);
            });
            await Each("TelegramOrigins", async row =>
            {
                var key = Key(row); var sourceId = row.Required("SourceUniqueId"); Need(sourceId == key.SourceId, "origin-delivery-identity-mismatch");
                var origin = new CloudTelegramOrigin(sourceId, key.Bot, key.Chat, key.Message, Sender(row), User(row));
                origins.Add(sourceId, (row, origin));
                await sink.SetAsync(CloudTelegramRecords.OriginKey(sourceId), origin, ct);
            });
            await Each("TelegramQueries", row => { queries.Add(Key(row), row); return Task.CompletedTask; });
            await Each("TelegramRouting", row => { routing.Add(Key(row), row); return Task.CompletedTask; });
            await Each("TelegramUpdates", CaptureUpdateState);
            foreach (var row in routing.Values) await Attempt(row, () => ConvertRouting(row));
            // Explicit /add_news never had a TelegramRouting row. Recover its source-level deduplication
            // from the approved intake receipt + origin + canonical Topic source index, not a new model run.
            await Each("TelegramUpdates", BuildUpdateSource);
            foreach (var (sourceId, value) in origins)
                await Attempt(value.Row, () =>
                {
                    var identity = new Identity(value.Origin.BotId, value.Origin.ChatId, value.Origin.MessageId);
                    Need(sources.TryGetValue(identity, out var bound) && bound.SenderId == value.Origin.SenderId && bound.InternalUser == value.Origin.InternalUser,
                        "origin-source-payload-missing");
                    Receipt(value.Row, CloudTelegramRecords.OriginKey(sourceId), identity.SourceKey); return Task.CompletedTask;
                });
            foreach (var (identity, row) in queries)
                if (!sources.ContainsKey(identity) || !routing.ContainsKey(identity)) await Gap(row, "query-source-context-missing");
            await Each("TelegramRoutingMedia", ConvertMedia);
            await Each("TelegramSubmissionReceipts", ConvertAccepted);
            await Each("TelegramCompletionDelivery", ConvertCompletion);
            await RetainOnlyBoundReadyDeliveries();
            await Each("TelegramReviewActions", ConvertReviewReceipt);
            await Each("TelegramClarificationActions", ConvertClarificationReceipt);
            await Each("TelegramPollState", async row =>
            {
                var bot = Bot(row); var offset = row.Number("NextOffset"); Need(offset >= 0, "invalid-poll-offset");
                var key = "telegram-poll-cursor:" + N(bot);
                await sink.SetAsync(key, new CloudTelegramMigratedPollCursor(bot, offset), ct); Receipt(row, key);
            });
            foreach (var item in sources.Values)
            {
                await sink.SetAsync(item.Key, item, ct);
                if (item.State == "Pending") await Signal(item.Key, item.RetryAtUtc ?? item.CreatedAtUtc);
            }
            foreach (var (key, delivery) in deliveries)
            {
                await sink.SetAsync(key, delivery, ct);
                if (delivery.State != "Pending") continue;
                var due = delivery.RetryAtUtc ?? delivery.CreatedAtUtc;
                if (delivery.Kind == "completion" && delivery.SourceUniqueId is string sourceId &&
                    accepted.GetValueOrDefault(sourceId) is { State: "Pending" } acceptance)
                {
                    var acceptanceDue = acceptance.RetryAtUtc ?? acceptance.CreatedAtUtc;
                    if (acceptanceDue > due) due = acceptanceDue;
                }
                if (pacing.TryGetValue(delivery.BotId, out var pace) && pace.NotBeforeUtc > due) due = pace.NotBeforeUtc;
                await Signal(key, due);
            }
            await Each("TelegramUpdates", ConvertUpdate);
            foreach (var table in source.Counts.Keys.Where(t => t.StartsWith("Telegram", StringComparison.Ordinal) && !Tables.Contains(t) && t != "TelegramReviewContexts"))
                await foreach (var row in source.RowsAsync(table, ct)) await Gap(row, "unsupported-telegram-table");
            foreach (var (row, keys) in receipts)
                if (!failedRows.Contains(row.ArchiveKey)) sink.MarkConverted(row, keys);
        }
        private async Task ConvertRouting(CloudLegacyRow row)
        {
            var identity = Key(row); var sender = Sender(row); var user = User(row); var payload = row.Required("Payload");
            using var document = Envelope(payload); MessageIdentity(document.RootElement, identity, sender);
            var route = row.Text("Route"); var decision = row.Text("Decision"); var token = row.Required("Token");
            // cl callback validation accepts an opaque 32-character selector; do not normalize it to a GUID.
            Need(token.Length == 32, "invalid-clarification-token");
            Need(route is null or "news" or "query" or "ambiguous", "unsupported-route");
            Need(decision is null or "confirmed" or "declined", "unsupported-decision");
            Need(decision is null || route == "ambiguous", "decision-route-mismatch");
            if (route != "ambiguous")
                Need(row.Required("Delivery") == "Pending" && row.Text("ResponseMessageId") is null && row.Text("ResponseChatId") is null &&
                    row.Text("Diagnostic") is null, "routing-delivery-context-conflict");
            var topic = row.OptionalId("TopicId");
            if (topicSources.TryGetValue(identity.SourceId, out var existing))
            { Need(topic is null || topic == existing, "source-topic-mismatch"); topic = existing; }
            if (topic is Guid topicId) Need(topics.GetValueOrDefault(topicId) == identity.SourceId, "source-topic-mismatch");
            if (origins.TryGetValue(identity.SourceId, out var origin))
                Need(origin.Origin.BotId == identity.Bot && origin.Origin.SenderId == sender && origin.Origin.InternalUser == user,
                    "source-authorization-owner-mismatch");
            var result = new CloudTelegramSource(identity.SourceKey, identity.Bot, identity.Chat, identity.Message, sender, user,
                payload, CloudTelegramRecords.Hash(payload), token, row.Time("CreatedAt"))
                { Route = route, Decision = decision, TopicId = topic, RetryAtUtc = row.OptionalTime("RetryAt") };
            var keys = new List<string> { identity.SourceKey };
            var terminal = updateStates.TryGetValue(identity, out var history) && (!history.Pending || IsRetiredOutcome(history.Terminal))
                ? history.Terminal : null;
            // A missing classifier result is not proof that no model call happened. Legacy MySQL has
            // no durable classifier/query Started marker, so migration cannot safely rerun or invent it.
            Need(route is not null || topic is not null || terminal is not null, "classifier-outcome-unknown");
            if (route == "query")
            {
                Need(topic is null, "query-topic-context-conflict");
                if (!queries.TryGetValue(identity, out var query))
                {
                    Need(terminal is not null, "query-interpretation-outcome-unknown");
                    result = Done(result, terminal);
                }
                else
                {
                    var request = query.Required("RequestJson"); var parsed = RadioQuery.Parse(request);
                    var answer = query.Text("AnswerText"); var state = DeliveryState(query.Required("Delivery"));
                    result = result with { QueryRequest = request, Answer = answer, RetryAtUtc = query.OptionalTime("RetryAt") };
                    if (answer is null)
                    {
                        Need(state == "Pending", "query-answer-missing-after-send");
                        // Search may have paid for an embedding before losing its answer snapshot.
                        Need(terminal is not null || parsed.Operation != "search", "query-answer-outcome-unknown");
                        result = Done(result, "legacy-query-retired");
                    }
                    else
                    {
                        var delivery = SourceDelivery(result, "query", answer, null, query, state);
                        if (state == "Pending") delivery = Retire(delivery, "legacy-query-retired");
                        AddDelivery(delivery); keys.Add(CloudTelegramRecords.DeliveryKey(identity.Bot, delivery.Id));
                        result = Done(result, state == "Pending" ? "legacy-query-retired" : "query-" + (state == "Denied" ? "unauthorized" : state.ToLowerInvariant()));
                    }
                    if (terminal is not null) result = Done(result, terminal);
                    var snapshotKey = "telegram-query-snapshot:" + N(identity.Bot) + ":" + N(identity.Chat) + ":" + N(identity.Message);
                    await sink.SetAsync(snapshotKey, new CloudTelegramMigratedQuerySnapshot(identity.SourceKey, request, answer, query.OptionalTime("SnapshotAt")), ct);
                    Receipt(query, keys.Append(snapshotKey).ToArray());
                }
            }
            else if (route == "ambiguous")
            {
                var state = DeliveryState(row.Required("Delivery"));
                var delivery = SourceDelivery(result, "clarification", $"Is message {N(identity.Message)} a news submission?", token, row, state);
                if (decision is not null) Need(state == "Sent", "clarification-decision-without-confirmed-report");
                if (topic is not null) result = Done(result, "persisted");
                else if (decision == "declined") result = Done(result, "clarification-declined");
                else if (decision == "confirmed") result = terminal is null ? result with { RetryAtUtc = null } : Done(result, terminal);
                else
                {
                    var outcome = result.CreatedAtUtc.AddHours(24) <= source.SnapshotUtc ? "clarification-expired" :
                        state is "Pending" or "Sent" ? "legacy-clarification-retired" : "clarification-" + (state == "Denied" ? "unauthorized" : state.ToLowerInvariant());
                    result = Done(result, terminal ?? outcome);
                }
                if (state == "Pending") delivery = Retire(delivery, "legacy-clarification-retired");
                AddDelivery(delivery); keys.Add(CloudTelegramRecords.DeliveryKey(identity.Bot, delivery.Id));
            }
            else if (topic is not null) result = Done(result, "persisted");
            else if (terminal is not null) result = Done(result, terminal);
            sources.Add(identity, result); Receipt(row, keys.ToArray());
        }
        private Task CaptureUpdateState(CloudLegacyRow row)
        {
            var bot = Bot(row); var id = UpdateId(row);
            using var document = Envelope(row.Required("Payload")); var update = document.RootElement;
            Need(Number(update, "update_id") == id, "update-envelope-identity-mismatch");
            if (!update.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return Task.CompletedTask;
            var identity = MessageKey(bot, message);
            if (!routing.TryGetValue(identity, out var route)) return Task.CompletedTask;
            MessageIdentity(update, identity, Sender(route));
            var outcome = row.Text("Outcome");
            var prior = updateStates.GetValueOrDefault(identity, (false, null, long.MaxValue));
            // Retirement belongs to the source, not to the individual update. A later
            // unhandled envelope cannot undo it; ordinary per-update failures are not sticky.
            var retired = IsRetiredOutcome(outcome);
            if (retired) Need((row.Text("InternalUser") is not string user || user == User(route)) &&
                (!IsRetiredOutcome(prior.Item2) || prior.Item2 == outcome), "conflicting-source-retirement");
            var terminal = outcome is "attachment-rejected" or "empty-submission" or "routing-unauthorized" or "query-unauthorized";
            var select = retired || terminal && !IsRetiredOutcome(prior.Item2) && id < prior.Item3;
            updateStates[identity] = (prior.Item1 || outcome is null, select ? outcome : prior.Item2, select ? id : prior.Item3);
            return Task.CompletedTask;
        }
        private Task BuildUpdateSource(CloudLegacyRow row)
        {
            var bot = Bot(row); var updateId = UpdateId(row); var payload = row.Required("Payload");
            using var document = Envelope(payload); var update = document.RootElement;
            Need(Number(update, "update_id") == updateId, "update-envelope-identity-mismatch");
            if (update.TryGetProperty("callback_query", out var callback))
            {
                CaptureCallback(bot, callback); return Task.CompletedTask;
            }
            if (!update.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return Task.CompletedTask;
            var outcome = row.Text("Outcome");
            var identity = MessageKey(bot, message);
            var hasOrigin = origins.TryGetValue(identity.SourceId, out var origin);
            if (outcome != "persisted" && row.OptionalId("TopicId") is null && !hasOrigin)
            {
                // Other completed source-affecting routes require their actual source context.
                if (outcome is not null && (outcome.StartsWith("query-", StringComparison.Ordinal) || outcome.StartsWith("clarification-", StringComparison.Ordinal)))
                    Need(sources.ContainsKey(MessageKey(bot, message)), "completed-update-source-context-missing");
                return Task.CompletedTask;
            }
            var sender = Number(message.GetProperty("from"), "id");
            var user = row.Text("InternalUser") ?? origin.Origin?.InternalUser;
            Need(!string.IsNullOrWhiteSpace(user) && user.Length <= 128, "invalid-internal-user");
            MessageIdentity(update, identity, sender);
            var topic = row.OptionalId("TopicId");
            if (topicSources.TryGetValue(identity.SourceId, out var existingTopic))
            { Need(topic is null || topic == existingTopic, "update-topic-source-mismatch"); topic = existingTopic; }
            Need(outcome != "persisted" || topic is not null, "update-topic-source-mismatch");
            Need(hasOrigin && origin.Origin is not null && origin.Origin.BotId == bot && origin.Origin.SenderId == sender && origin.Origin.InternalUser == user,
                "persisted-update-origin-missing-or-conflicting");
            if (sources.TryGetValue(identity, out var existing))
            {
                Need(existing.SenderId == sender && existing.InternalUser == user && (topic is null || existing.TopicId == topic), "source-authorization-owner-mismatch");
                if (!fallbackUpdates.TryGetValue(identity, out var first) || first <= updateId) return Task.CompletedTask;
            }
            var token = CloudTelegramRecords.Hash(identity.SourceKey)[..32].ToLowerInvariant();
            sources[identity] = new(identity.SourceKey, bot, identity.Chat, identity.Message, sender, user!, payload,
                CloudTelegramRecords.Hash(payload), token, source.SnapshotUtc)
                { State = topic is null ? "Pending" : "Done", Route = "news", TopicId = topic, Outcome = topic is null ? null : "persisted",
                    RetryAtUtc = topic is null ? row.OptionalTime("RetryAt") : null };
            fallbackUpdates[identity] = updateId; return Task.CompletedTask;
        }
        private async Task ConvertUpdate(CloudLegacyRow row)
        {
            var bot = Bot(row); var id = UpdateId(row); var payload = row.Required("Payload");
            using var document = Envelope(payload); Need(Number(document.RootElement, "update_id") == id, "update-envelope-identity-mismatch");
            var outcome = row.Text("Outcome"); Need(KnownOutcome(outcome), "unsupported-update-outcome");
            var attempts = checked((int)row.Number("Attempts")); Need(attempts is >= 0 and <= 1000000, "invalid-update-attempts");
            var due = row.OptionalTime("RetryAt");
            if (document.RootElement.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object &&
                message.TryGetProperty("chat", out var chat) && chat.TryGetProperty("id", out var chatId) && chatId.TryGetInt64(out var c) &&
                message.TryGetProperty("message_id", out var messageId) && messageId.TryGetInt64(out var m) && sources.TryGetValue(new(bot, c, m), out var bound))
            {
                if (outcome is null && bound.State is "Done" or "Denied" or "Uncertain") outcome = bound.Outcome;
                if (bound.State == "Pending" && bound.RetryAtUtc > due) due = bound.RetryAtUtc;
            }
            // Retain undispatched old envelopes as history, not as fresh admission under the new rules.
            // Already accepted news/confirmations have independent source intents; Review remains active.
            else if (outcome is null && !(document.RootElement.TryGetProperty("callback_query", out var callback) &&
                callback.ValueKind == JsonValueKind.Object && callback.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.String && data.GetString()!.StartsWith("rv:", StringComparison.Ordinal)))
                outcome = "legacy-update-retired";
            var key = CloudTelegramUpdateStore.UpdateKey(bot, id);
            var record = new CloudTelegramUpdate(bot, id, payload, CloudTelegramRecords.Hash(payload), source.SnapshotUtc)
                { Outcome = outcome, RetryAtUtc = outcome is not null && row.Text("Outcome") is null ? null : due };
            await sink.SetAsync(key, record, ct);
            var metadataKey = "telegram-update-metadata:" + N(bot) + ":" + id.ToString("D20", CultureInfo.InvariantCulture);
            await sink.SetAsync(metadataKey, new CloudTelegramMigratedUpdateMetadata(bot, id, row.Text("Outcome"), row.Text("InternalUser"),
                row.OptionalId("TopicId"), attempts, row.OptionalTime("RetryAt")), ct);
            if (outcome is null) await Signal(key, due ?? source.SnapshotUtc);
            Receipt(row, key, metadataKey);
        }
        private async Task ConvertMedia(CloudLegacyRow row)
        {
            var identity = Key(row); Need(sources.TryGetValue(identity, out var bound), "media-source-context-missing");
            var hash = row.Required("SourceHash"); Need(HashValid(hash) && hash == bound!.PayloadHash, "media-source-hash-mismatch");
            var state = row.Required("WorkState"); Need(state is "Staged" or "Complete" or "Failed" or "Started" or "Expired", "unsupported-media-work-state");
            var encoded = row.Text("Originals"); var originals = Array.Empty<SubmissionOriginal>();
            if (encoded is not null)
            {
                Need(encoded.Length <= 24 * 1024 * 1024, "media-staging-bound-exceeded");
                var bytes = Convert.FromBase64String(encoded);
                originals = JsonSerializer.Deserialize<SubmissionOriginal[]>(bytes) ?? throw new MappingException("invalid-staged-originals");
                Need(originals.All(o => o is not null && o.Info is not null && o.Bytes is not null), "invalid-staged-originals");
                Need(originals.Length is >= 1 and <= 2 && originals.Sum(o => (long)o.Bytes.Length) <= 12 * 1024 * 1024, "invalid-staged-originals");
                Need(originals.Select(o => o.Info.Id).Distinct().Count() == originals.Length, "duplicate-staged-original-identity");
                foreach (var original in originals)
                {
                    var info = original.Info;
                    Need(info.Id != Guid.Empty && info.Kind is AttachmentKind.OriginalImage or AttachmentKind.OriginalVoice &&
                        info.FileName is not null && info.MediaType is not null && info.ByteLength == original.Bytes.LongLength &&
                        info.ByteLength <= CloudTelegramApi.FileLimit && info.Sha256 == Convert.ToHexString(SHA256.HashData(original.Bytes)), "staged-original-integrity-mismatch");
                    await using var input = new MemoryStream(original.Bytes, writable: false);
                    await sink.AddAttachmentAsync(info.Id, input, info.ByteLength, info.Sha256, ct);
                }
            }
            var created = row.Time("CreatedAt");
            var available = encoded is not null && state != "Expired" && created.AddHours(24) > source.SnapshotUtc;
            var record = new CloudTelegramMediaRecord(hash, created, originals.Select(o => o.Info).ToArray())
            {
                Available = available, State = state, CapabilityIdentity = row.Text("CapabilityIdentity"), Interpretation = row.Text("Interpretation")
            };
            await sink.SetAsync(identity.MediaKey, record, ct);
            Need(state != "Started", "media-call-outcome-unknown");
            if (bound!.State == "Pending" && bound.TopicId is null && (bound.Route == "news" || bound.Decision == "confirmed"))
                Need(available, "pending-source-originals-unavailable");
            Receipt(row, identity.MediaKey, identity.SourceKey);
        }
        private async Task ConvertAccepted(CloudLegacyRow row)
        {
            var identity = Key(row); var topic = row.Id("TopicId");
            Need(origins.TryGetValue(identity.SourceId, out var origin) && origin.Origin.BotId == identity.Bot,
                "submission-receipt-origin-mismatch");
            Need(topic != Guid.Empty && topicSources.GetValueOrDefault(identity.SourceId) == topic &&
                sources.TryGetValue(identity, out var bound) && bound.TopicId == topic &&
                bound.SenderId == origin.Origin.SenderId && bound.InternalUser == origin.Origin.InternalUser,
                "submission-receipt-topic-mismatch");
            var ready = row.OptionalId("ReadyAttemptId");
            if (ready is Guid attempt)
            {
                Need(attempt != Guid.Empty && completions.TryGetValue(attempt, out var completion) &&
                    completion.Id("TopicId") == topic && completion.Text("SourceUniqueId") == identity.SourceId &&
                    IsReady(completion.Required("FinalFolder")), "submission-receipt-ready-binding-mismatch");
                if (completions[attempt].Required("FinalFolder") == "Review") ReviewToken(attempt);
            }
            var state = DeliveryState(row.Required("State"));
            var message = OptionalNumber(row, "ResponseMessageId"); var chat = OptionalNumber(row, "ResponseChatId");
            ValidateResponse(state, identity.Chat, message, chat);
            var delivery = new CloudTelegramDelivery(CloudTelegramRecords.AcceptedId(identity.Bot, identity.Chat, identity.Message),
                identity.Bot, "accepted", identity.Chat, origin.Origin.SenderId, origin.Origin.InternalUser, TelegramSubmission.Accepted, null, row.Time("UpdatedAt"))
            {
                SourceUniqueId = identity.SourceId, ReadyAttemptId = ready, State = state,
                Diagnostic = row.Required("State") == "Sending" ? "remote-outcome-unknown" : row.Text("Diagnostic"),
                RetryAtUtc = state == "Pending" ? row.OptionalTime("RetryAt") : null, ResponseMessageId = message, ResponseChatId = chat
            };
            AddDelivery(delivery); accepted.Add(identity.SourceId, delivery);
            var keys = new List<string> { CloudTelegramRecords.DeliveryKey(identity.Bot, delivery.Id), CloudTelegramRecords.OriginKey(identity.SourceId), identity.SourceKey };
            if (row.Text("SubmissionAddressing") is string json)
            {
                var addressing = JsonSerializer.Deserialize<SubmissionAddressing>(json) ?? throw new InvalidDataException("Invalid submission addressing.");
                var key = SubmissionAddressing.Key(topic);
                await sink.SetAsync(key, addressing, ct); keys.Add(key);
            }
            Receipt(row, keys.ToArray());
        }
        private Task ConvertCompletion(CloudLegacyRow row)
        {
            var attempt = row.Id("AttemptId"); existingCompletionDeliveries.Add(attempt); var bot = Bot(row);
            Need(completions.TryGetValue(attempt, out var completion), "completion-context-missing");
            var sourceId = completion!.Text("SourceUniqueId");
            Need(sourceId is not null && origins.TryGetValue(sourceId, out _), "completion-origin-missing");
            var origin = origins[sourceId!].Origin; Need(origin.BotId == bot, "completion-bot-owner-mismatch");
            Need(topicSources.GetValueOrDefault(sourceId) == completion.Id("TopicId"), "completion-topic-source-mismatch");
            var delivery = CompletionDelivery(completion, origin, DeliveryState(row.Required("State")),
                row.Required("State") == "Sending" ? "remote-outcome-unknown" : row.Text("Diagnostic"),
                row.OptionalTime("RetryAt"), OptionalNumber(row, "ResponseMessageId"), OptionalNumber(row, "ResponseChatId"));
            AddDelivery(delivery); Receipt(row, CloudTelegramRecords.DeliveryKey(bot, delivery.Id)); return Task.CompletedTask;
        }
        private async Task RetainOnlyBoundReadyDeliveries()
        {
            // Only a 015 reservation proves intent without a delivery row. Never scan old completion
            // snapshots for work, and never replace an existing incompatible or uncertain ledger row.
            foreach (var (sourceId, acceptance) in accepted)
                if (acceptance.ReadyAttemptId is Guid attempt && !existingCompletionDeliveries.Contains(attempt))
                    AddDelivery(CompletionDelivery(completions[attempt], origins[sourceId].Origin, "Pending", null, null, null, null));

            var firstReady = completions.Values.Where(c => c.Text("SourceUniqueId") is { } sourceId &&
                    topicSources.GetValueOrDefault(sourceId) == c.Id("TopicId") && IsReady(c.Required("FinalFolder")))
                .GroupBy(c => c.Required("SourceUniqueId"), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, FirstLegacyReady, StringComparer.Ordinal);
            foreach (var group in deliveries.Where(pair => pair.Value.Kind == "completion").ToArray().GroupBy(pair => pair.Value.SourceUniqueId!))
            {
                var ready = group.Where(pair => IsReady(completions[Guid.ParseExact(pair.Value.Id, "D")].Required("FinalFolder"))).ToArray();
                var acceptance = accepted.GetValueOrDefault(group.Key);
                // On 014, retain at most one explicitly queued ready send; a settled ready delivery
                // takes precedence over any other Pending ledger rows for the same origin.
                var selected = acceptance?.ReadyAttemptId?.ToString("D");
                if (acceptance is null && firstReady.TryGetValue(group.Key, out var first) &&
                    ready.Any(pair => pair.Value.Id == first && pair.Value.State == "Pending")) selected = first;
                if (ready.Any(pair => pair.Value.Id != selected && pair.Value.State is "Sent" or "Uncertain" or "Denied")) selected = null;
                // Same durable legacy slot read by CloudTelegramRecovery. A slot alone never creates a send.
                if (acceptance is null && selected is not null)
                    await sink.SetAsync("telegram-legacy-ready:" + CloudTelegramRecords.Hash(group.Key), new { AttemptId = Guid.ParseExact(selected, "D") }, ct);
                foreach (var (key, delivery) in group)
                {
                    if (delivery.State != "Pending") continue;
                    var folder = completions[Guid.ParseExact(delivery.Id, "D")].Required("FinalFolder");
                    deliveries[key] = !IsReady(folder) ? Retire(delivery, "not-ready-outcome") :
                        delivery.Id != selected ? Retire(delivery, "superseded-ready-attempt") :
                        acceptance is { State: "Denied" } ? delivery with { State = "Denied", Diagnostic = "sender-no-longer-authorized", RetryAtUtc = null } : delivery;
                }
            }
        }
        private string? FirstLegacyReady(IEnumerable<CloudLegacyRow> group)
        {
            var earliest = group.Min(c => c.Time("CompletedAt"));
            var tied = group.Where(c => c.Time("CompletedAt") == earliest).ToArray();
            if (tied.Length == 1) return tied[0].Id("AttemptId").ToString("D");
            // Only historical Review contexts captured a revision. Do not resolve a tie using
            // a random attempt ID or a revision substituted during import.
            if (tied.Any(c => c.Required("FinalFolder") != "Review" || !reviewContexts.ContainsKey(c.Id("AttemptId")))) return null;
            var ordered = tied.Select(c => c.Id("AttemptId")).Select(id => (Id: id, reviewContexts.GetValueOrDefault(id).Revision))
                .OrderBy(c => c.Revision).ToArray();
            return ordered[0].Revision > 0 && ordered[0].Revision < ordered[1].Revision ? ordered[0].Id.ToString("D") : null;
        }
        private static bool IsReady(string folder) => folder is "Inbox" or "Review";
        private static CloudTelegramDelivery Retire(CloudTelegramDelivery row, string diagnostic)
            => row with { State = "Rejected", Diagnostic = diagnostic, RetryAtUtc = null };
        private string? ReviewToken(Guid attempt)
        {
            if (!reviewContexts.TryGetValue(attempt, out var context)) return null;
            var token = context.Token;
            Need(token is { Length: 32 } && token.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'), "invalid-review-token");
            return token;
        }
        private CloudTelegramDelivery CompletionDelivery(CloudLegacyRow row, CloudTelegramOrigin origin, string state, string? diagnostic,
            DateTime? retry, long? message, long? chat)
        {
            var folder = row.Required("FinalFolder"); Need(TelegramNotifications.IsCompletionFolder(folder), "unsupported-completion-folder");
            var attempt = row.Id("AttemptId"); var token = folder == "Review" ? ReviewToken(attempt) : null;
            ValidateResponse(state, origin.ChatId, message, chat);
            return new(attempt.ToString("D"), origin.BotId, "completion", origin.ChatId, origin.SenderId, origin.InternalUser,
                TelegramNotifications.Format(row.Text("Title"), folder), token, row.Time("CompletedAt"))
            {
                SourceUniqueId = origin.SourceUniqueId,
                State = state, Diagnostic = state == "Uncertain" && diagnostic is null ? "remote-outcome-unknown" : diagnostic,
                RetryAtUtc = state == "Pending" ? retry : null, ResponseMessageId = message, ResponseChatId = chat
            };
        }
        private Task ConvertReviewReceipt(CloudLegacyRow row)
        {
            var bot = Bot(row); var query = row.Required("QueryId"); Need(QueryValid(query), "invalid-review-query-id");
            var hash = row.Required("RequestHash"); Need(HashValid(hash), "invalid-review-receipt-hash");
            var outcome = row.Required("Outcome"); Need(outcome is "accepted" or "rejected" or "stale" or "unauthorized" or "invalid" or "title-required" or "choose-original", "unsupported-review-receipt-outcome");
            var topic = row.OptionalId("TopicId"); Need(topic is null || topics.ContainsKey(topic.Value), "review-receipt-topic-missing");
            var key = "telegram-review:" + N(bot) + ":" + CloudTelegramRecords.Hash(query);
            Receipt(row, key);
            // Same field names and hash algorithm as both old/new Review services; no token substitution.
            return sink.SetAsync(key, new { Hash = hash, Outcome = outcome, TopicId = topic }, ct);
        }
        private async Task ConvertClarificationReceipt(CloudLegacyRow row)
        {
            var bot = Bot(row); var query = row.Required("CallbackId"); Need(QueryValid(query), "invalid-clarification-query-id");
            var hash = row.Required("PayloadHash"); Need(HashValid(hash), "invalid-clarification-receipt-hash");
            var outcome = row.Text("Outcome"); Need(outcome is not null, "clarification-receipt-outcome-unknown");
            Need(outcome is "confirmed-pending" or "confirmed" or "declined" or "already-handled" or "invalid" or "stale" or "unauthorized" or
                "attachment-rejected" or "empty-submission" or "routing-unauthorized" or "clarification-expired", "unsupported-clarification-receipt-outcome");
            string? sourceKey = null;
            if (outcome == "confirmed-pending")
            {
                Need(callbackSources.TryGetValue((bot, query, hash), out var identity) && sources.TryGetValue(identity, out _), "clarification-receipt-context-missing");
                var bound = sources[identity]; Need(bound.Decision == "confirmed", "clarification-receipt-decision-mismatch"); sourceKey = bound.Key;
            }
            else if (outcome is "attachment-rejected" or "empty-submission" or "routing-unauthorized" or "clarification-expired" &&
                callbackSources.TryGetValue((bot, query, hash), out var stopped) && sources.TryGetValue(stopped, out var bound) && bound.TopicId is null)
            {
                // A completed permanent-failure receipt must not become newly runnable source work.
                sources[stopped] = Done(bound, outcome); sourceKey = bound.Key;
            }
            var key = "telegram-clarification:" + N(bot) + ":" + CloudTelegramRecords.Hash(query);
            await sink.SetAsync(key, new CloudTelegramClarificationReceipt(hash, outcome!, sourceKey), ct); Receipt(row, key);
        }
        private void CaptureCallback(long bot, JsonElement callback)
        {
            if (callback.ValueKind != JsonValueKind.Object || !callback.TryGetProperty("id", out var query) || query.ValueKind != JsonValueKind.String ||
                !callback.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String) return;
            var text = data.GetString()!; var queryId = query.GetString()!;
            if (!QueryValid(queryId) || text.Length != 37 || !text.StartsWith("cl:", StringComparison.Ordinal) || text[35] != ':' || text[36] is not ('a' or 'r')) return;
            if (callback.TryGetProperty("inline_message_id", out _) || callback.TryGetProperty("game_short_name", out _)) return;
            if (!callback.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
                !message.TryGetProperty("chat", out var chat) || !message.TryGetProperty("from", out var author) ||
                !callback.TryGetProperty("from", out var from)) return;
            if (Number(author, "id") != bot || author.GetProperty("is_bot").ValueKind != JsonValueKind.True || from.GetProperty("is_bot").ValueKind != JsonValueKind.False) return;
            var chatId = Number(chat, "id"); var sender = Number(from, "id"); var report = Number(message, "message_id");
            var bound = sources.SingleOrDefault(s => s.Key.Bot == bot && s.Key.Chat == chatId && s.Value.Token == text.Substring(3, 32));
            if (bound.Value is null || bound.Value.SenderId != sender) return;
            var deliveryKey = CloudTelegramRecords.DeliveryKey(bot, SourceDeliveryId(bound.Value, "clarification"));
            if (!deliveries.TryGetValue(deliveryKey, out var delivery) || delivery.State != "Sent" || delivery.ResponseChatId != chatId || delivery.ResponseMessageId != report) return;
            callbackSources.TryAdd((bot, queryId, CloudTelegramRecords.Hash(callback.GetRawText())), bound.Key);
        }
        private static CloudTelegramSource Done(CloudTelegramSource row, string outcome)
            => row with { State = "Done", Outcome = outcome, RetryAtUtc = null, Owner = null, LeaseUntilUtc = null };
        private static string SourceDeliveryId(CloudTelegramSource row, string kind) => kind + "~" + CloudTelegramRecords.Hash(row.Key);
        private static CloudTelegramDelivery SourceDelivery(CloudTelegramSource source, string kind, string text, string? token, CloudLegacyRow row, string state)
        {
            var response = OptionalNumber(row, "ResponseMessageId"); var chat = OptionalNumber(row, "ResponseChatId");
            ValidateResponse(state, source.ChatId, response, chat);
            return new(SourceDeliveryId(source, kind), source.BotId, kind, source.ChatId, source.SenderId, source.InternalUser, text, token, source.CreatedAtUtc)
            {
                State = state, ResponseMessageId = response, ResponseChatId = chat,
                RetryAtUtc = state == "Pending" ? row.OptionalTime("RetryAt") : null,
                Diagnostic = row.Required("Delivery") == "Sending" ? "remote-outcome-unknown" : row.Text("Diagnostic")
            };
        }
        private void AddDelivery(CloudTelegramDelivery row)
        {
            var key = CloudTelegramRecords.DeliveryKey(row.BotId, row.Id);
            Need(deliveries.TryAdd(key, row), "conflicting-delivery-identity");
        }
        private Task Signal(string key, DateTime due) => sink.SetAsync("signal:telegram:" + key, new CloudWorkSignal("telegram", key, due), ct);
        private void Receipt(CloudLegacyRow row, params string[] keys) => receipts.Add((row, keys));
        private async Task Each(string table, Func<CloudLegacyRow, Task> action)
        { await foreach (var row in source.RowsAsync(table, ct)) await Attempt(row, () => action(row)); }
        private async Task Attempt(CloudLegacyRow row, Func<Task> action)
        {
            try { await action(); }
            catch (MappingException error) { await Gap(row, error.Code); }
            catch (Exception error) when (error is JsonException or FormatException or OverflowException or KeyNotFoundException or
                ArgumentException or InvalidOperationException or InvalidDataException)
            { await Gap(row, "invalid-legacy-value"); }
        }
        private async Task Gap(CloudLegacyRow row, string code)
        {
            if (!failedRows.Add(row.ArchiveKey)) return;
            var gap = new CloudTelegramMappingGap(row.Table, row.Ordinal, code, row.ArchiveKey); Gaps.Add(gap);
            await sink.SetAsync("telegram-mapping-gap:" + row.Table + ":" + row.Ordinal.ToString("D12", CultureInfo.InvariantCulture), gap, ct);
        }
        private static void Need([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string code)
        { if (!condition) throw new MappingException(code); }
        private static long Bot(CloudLegacyRow row) { var bot = row.Number("BotId"); Need(bot > 0, "invalid-bot-id"); return bot; }
        private static long Sender(CloudLegacyRow row) { var sender = row.Number("SenderId"); Need(sender > 0, "invalid-sender-id"); return sender; }
        private static string User(CloudLegacyRow row)
        { var user = row.Required("InternalUser"); Need(!string.IsNullOrWhiteSpace(user) && user.Length <= 128, "invalid-internal-user"); return user; }
        private static long UpdateId(CloudLegacyRow row)
        { var id = row.Number("UpdateId"); Need(id >= 0 && id < long.MaxValue, "invalid-update-id"); return id; }
        private static Identity Key(CloudLegacyRow row)
        {
            var key = new Identity(Bot(row), row.Number("ChatId"), row.Number("MessageId"));
            Need(key.Chat != 0 && key.Message > 0, "invalid-source-identity"); return key;
        }
        private static Identity MessageKey(long bot, JsonElement message)
            => new(bot, Number(message.GetProperty("chat"), "id"), Number(message, "message_id"));
        private static void MessageIdentity(JsonElement update, Identity identity, long sender)
        {
            Need(update.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object, "source-envelope-message-missing");
            Need(MessageKey(identity.Bot, message) == identity && sender > 0 && identity.Chat != 0 && identity.Message > 0 &&
                message.TryGetProperty("from", out var from) && Number(from, "id") == sender && from.GetProperty("is_bot").ValueKind == JsonValueKind.False &&
                !message.TryGetProperty("sender_chat", out _), "source-envelope-identity-mismatch");
        }
        private static JsonDocument Envelope(string payload)
        {
            Need(Encoding.UTF8.GetByteCount(payload) <= TelegramWebhookAcceptance.MaxBodyBytes, "legacy-envelope-exceeds-cloud-bound");
            var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = TelegramWebhookAcceptance.MaxJsonDepth });
            if (document.RootElement.ValueKind != JsonValueKind.Object) { document.Dispose(); throw new MappingException("invalid-legacy-envelope"); }
            return document;
        }
        private static long Number(JsonElement element, string property)
        {
            Need(element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
                value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _), "invalid-envelope-number");
            return element.GetProperty(property).GetInt64();
        }
        private static long? OptionalNumber(CloudLegacyRow row, string column) => row.Text(column) is null ? null : row.Number(column);
        private static string DeliveryState(string state) => state switch
        {
            "Pending" or "Sent" or "Rejected" or "Uncertain" => state,
            "Sending" => "Uncertain", "Unauthorized" => "Denied",
            _ => throw new MappingException("unsupported-delivery-state")
        };
        private static void ValidateResponse(string state, long expectedChat, long? message, long? chat)
        {
            if (state == "Sent") Need(message > 0 && chat == expectedChat, "sent-response-binding-missing-or-conflicting");
            else Need(message is null && chat is null, "non-sent-response-binding-conflict");
        }
        private static bool HashValid(string hash) => hash.Length == 64 && hash.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
        private static bool QueryValid(string query) => query.Length is > 0 and <= 128 && !query.Any(char.IsControl);
        private static string N(long number) => number.ToString(CultureInfo.InvariantCulture);
        private static bool IsRetiredOutcome(string? outcome) => outcome is "query-retired" or "clarification-retired";
        private static bool KnownOutcome(string? outcome) => IsRetiredOutcome(outcome) || outcome is null or "persisted" or "unauthorized-or-unsupported" or "ignored-group-message" or
            "unsupported-input" or "empty-submission" or "unsupported-update" or "attachment-rejected" or "routing-unauthorized" or
            "query-sent" or "query-rejected" or "query-uncertain" or "query-unauthorized" or
            "clarification-sent" or "clarification-rejected" or "clarification-uncertain" or "clarification-expired" or "clarification-declined" or
            "clarification-confirmed" or "clarification-confirmed-pending" or "clarification-invalid" or "clarification-stale" or
            "clarification-unauthorized" or "clarification-already-handled" or "clarification-attachment-rejected" or "clarification-empty-submission" or
            "clarification-routing-unauthorized" or "review-accepted" or "review-rejected" or "review-already-handled" or "review-stale" or "review-unauthorized" or "review-invalid" or "review-title-required" or "review-choose-original";
    }
}
