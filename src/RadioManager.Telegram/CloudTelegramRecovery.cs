using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Storage;

namespace RadioManager.Telegram;

/// <summary>Storage-only recovery. No bot identity, credentials, provider clients or remote sends.</summary>
public static class CloudTelegramRecovery
{
    internal static string SignalKey(string workKey) => "signal:telegram:" + workKey;
    internal static void SignalUpdate(WorkspaceTransaction tx, string key, CloudTelegramUpdate row, DateTime? due = null)
        => Signal(tx, key, row.Outcome is null ? due ?? row.RetryAtUtc ?? row.AcceptedAtUtc : null);
    internal static void SignalSource(WorkspaceTransaction tx, CloudTelegramSource row)
        => Signal(tx, row.Key, row.State == "Working" ? row.LeaseUntilUtc ?? row.CreatedAtUtc : row.State == "Pending" ? row.RetryAtUtc ?? row.CreatedAtUtc : null);
    internal static async Task SignalSendAsync(WorkspaceTransaction tx, CloudTelegramDelivery row, CloudTelegramPacing? pace,
        CancellationToken ct, CloudTelegramDelivery? receipt = null)
    {
        var key = CloudTelegramRecords.DeliveryKey(row.BotId, row.Id);
        var due = SendDue(row, pace, receipt);
        // Any non-delete signal write emits an immediate queue notification. A blocked send must not
        // keep emitting one simply because another worker inspected the same future deadline.
        if (!await SignalMatches(tx, key, due, ct)) Signal(tx, key, due);
        // Transfer only this completion's transport hint to its own durable send intent.
        if (row.Kind == "completion") tx.Delete("signal:delivery:" + row.Id);
    }
    private static DateTime? SendDue(CloudTelegramDelivery row, CloudTelegramPacing? pace, CloudTelegramDelivery? receipt = null)
    {
        if (row.State == "Sending") return row.LeaseUntilUtc ?? row.CreatedAtUtc;
        if (row.State != "Pending") return null;
        var due = row.RetryAtUtc ?? row.CreatedAtUtc;
        if (pace is not null)
        {
            if (pace.NotBeforeUtc > due) due = pace.NotBeforeUtc;
            if (pace.Owner is not null && pace.LeaseUntilUtc > due) due = pace.LeaseUntilUtc.Value;
        }
        // The receipt retains its own wake. A ready row may not wake before that work can progress.
        if (receipt is not null && SendDue(receipt, pace) is DateTime receiptDue && receiptDue > due) due = receiptDue;
        return due;
    }
    private sealed record LegacyReady(Guid AttemptId);
    // An unreadable identity makes the provenance of a same-second tie unknown. It must not
    // block unrelated sources whose first completion is unambiguous. Never rewrite the archive.
    private static async Task<HashSet<Guid>?> ArchivedAttemptIdsAsync(WorkspaceSnapshot snapshot, CancellationToken ct)
    {
        var ids = new HashSet<Guid>();
        foreach (var key in snapshot.Keys("legacy-sql:ProcessingCompletions:"))
        {
            using var row = await snapshot.GetAsync<JsonDocument>(key, ct);
            if (row?.RootElement is not { ValueKind: JsonValueKind.Object } record ||
                !record.TryGetProperty("Cells", out var cells) || cells.ValueKind != JsonValueKind.Array) return null;
            Guid? attempt = null;
            foreach (var cell in cells.EnumerateArray())
            {
                if (cell.ValueKind != JsonValueKind.Object || !cell.TryGetProperty("Name", out var name) || name.ValueKind != JsonValueKind.String) return null;
                if (!name.ValueEquals("AttemptId")) continue;
                if (attempt.HasValue || !cell.TryGetProperty("Value", out var value) || value.ValueKind != JsonValueKind.String ||
                    value.GetString() is not { Length: 36 } text || !Guid.TryParseExact(text, "D", out var id) || id == Guid.Empty) return null;
                attempt = id;
            }
            if (attempt is not Guid known || !ids.Add(known)) return null;
        }
        return ids;
    }
    private static string LegacyReadyKey(CloudTelegramOrigin origin) => "telegram-legacy-ready:" + CloudTelegramRecords.Hash(origin.SourceUniqueId);
    private const string CompletionSignalPrefix = "signal:delivery:";
    private static bool IsReady(CloudCompletionRecord completion) => completion.AttemptId != Guid.Empty && completion.TopicId != Guid.Empty &&
        (completion.FinalFolder == SystemFolder.Inbox || completion.FinalFolder == SystemFolder.Review && (completion.ReviewToken is null ||
            completion.ReviewToken is { Length: 32 } token && token.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')));
    internal sealed record ReadyContext(CloudCompletionRecord Completion, CloudTelegramOrigin Origin, CloudTelegramDelivery? Receipt);
    private static async Task<ReadyContext?> ReadReadyAsync(WorkspaceSnapshot snapshot, string id, CancellationToken ct)
    {
        if (!Guid.TryParseExact(id, "D", out var attempt) || id != attempt.ToString("D")) return null;
        var completion = await snapshot.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(attempt), ct);
        if (completion is null || completion.AttemptId != attempt || !IsReady(completion) || completion.SourceUniqueId is not { } source) return null;
        var origin = await CloudTelegramRecords.BoundOriginAsync(snapshot, source, completion.TopicId, ct);
        if (origin is null) return null;
        var receiptId = CloudTelegramRecords.AcceptedId(origin.BotId, origin.ChatId, origin.MessageId);
        var receipt = await snapshot.GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(origin.BotId, receiptId), ct);
        if (receipt is not null && (receipt.Kind != "accepted" || receipt.Id != receiptId || receipt.SourceUniqueId != source ||
            !CloudTelegramRecords.MatchesOrigin(receipt, origin))) return null;
        return new(completion, origin, receipt);
    }
    internal static async Task<ReadyContext?> BoundReadyAsync(WorkspaceSnapshot snapshot, CloudTelegramDelivery row, CancellationToken ct)
    {
        var ready = await ReadReadyAsync(snapshot, row.Id, ct);
        if (ready is null || !CloudTelegramRecords.MatchesOrigin(row, ready.Origin) ||
            row.SourceUniqueId is not null && row.SourceUniqueId != ready.Origin.SourceUniqueId ||
            ready.Completion.FinalFolder == SystemFolder.Review && row.Token is not null && row.Token != ready.Completion.ReviewToken) return null;
        var attempt = ready.Receipt is not null ? ready.Receipt.ReadyAttemptId :
            (await snapshot.GetAsync<LegacyReady>(LegacyReadyKey(ready.Origin), ct))?.AttemptId;
        return attempt == ready.Completion.AttemptId ? ready : null;
    }
    internal static async Task SignalReceiptReadyAsync(WorkspaceTransaction tx, CloudTelegramDelivery receipt, CloudTelegramPacing? pace, CancellationToken ct)
    {
        if (receipt.Kind != "accepted" || receipt.ReadyAttemptId is not Guid attempt) return;
        var key = CloudTelegramRecords.DeliveryKey(receipt.BotId, attempt.ToString("D"));
        if (await tx.GetAsync<CloudTelegramDelivery>(key, ct) is { Kind: "completion", State: "Pending" } ready &&
            ready.Id == attempt.ToString("D") && ready.BotId == receipt.BotId && ready.ChatId == receipt.ChatId &&
            ready.SenderId == receipt.SenderId && ready.InternalUser == receipt.InternalUser &&
            (ready.SourceUniqueId is null || ready.SourceUniqueId == receipt.SourceUniqueId))
        {
            if (receipt.State == "Denied")
            {
                ready = ready with { State = "Denied", Diagnostic = "sender-no-longer-authorized", RetryAtUtc = null };
                tx.Set(key, ready);
            }
            await SignalSendAsync(tx, ready, pace, ct, receipt);
        }
    }
    private static void Signal(WorkspaceTransaction tx, string key, DateTime? due)
    {
        if (due is DateTime when) CloudRecords.Signal(tx, "telegram", key, when);
        else tx.Delete(SignalKey(key));
    }
    private static async Task<bool> SignalMatches(WorkspaceSnapshot snapshot, string key, DateTime? due, CancellationToken ct)
    {
        var signal = await snapshot.GetAsync<CloudWorkSignal>(SignalKey(key), ct);
        return due is null ? signal is null : signal == new CloudWorkSignal("telegram", key, due.Value);
    }
    internal static string? UpdateSourceKey(CloudTelegramUpdate update)
    {
        using var doc = JsonDocument.Parse(update.Payload);
        if (!doc.RootElement.TryGetProperty("message", out var message) || !message.TryGetProperty("chat", out var chat) ||
            !chat.TryGetProperty("id", out var chatId) || !chatId.TryGetInt64(out var c) ||
            !message.TryGetProperty("message_id", out var messageId) || !messageId.TryGetInt64(out var m)) return null;
        return "telegram-source:" + update.BotId + ":" + c + ":" + m;
    }
    private static DateTime UpdateDue(CloudTelegramUpdate row, CloudTelegramSource? source)
    {
        var due = row.RetryAtUtc ?? row.AcceptedAtUtc;
        var ownedDue = source?.State == "Working" ? source.LeaseUntilUtc : source?.State == "Pending" ? source.RetryAtUtc : null;
        return ownedDue > due ? ownedDue.Value : due;
    }
    private static async Task<bool> RecoverReadyIntentsAsync(AzureWorkspace workspace, WorkspaceSnapshot snapshot,
        IReadOnlyList<CloudTelegramDelivery> sends, CancellationToken ct)
    {
        var hints = snapshot.Keys(CompletionSignalPrefix).Select(k => k[CompletionSignalPrefix.Length..])
            .Where(id => Guid.TryParseExact(id, "D", out var parsed) && id == parsed.ToString("D")).ToHashSet(StringComparer.Ordinal);
        var sendKeys = snapshot.Keys("telegram-send:").ToHashSet(StringComparer.Ordinal);
        var ids = hints.Concat(sends.Where(s => s.Kind == "accepted" && s.ReadyAttemptId is Guid attempt && s.State != "Denied" &&
                    !sendKeys.Contains(CloudTelegramRecords.DeliveryKey(s.BotId, attempt.ToString("D"))))
                .Select(s => s.ReadyAttemptId!.Value.ToString("D")))
            .Concat(sends.Where(s => s is { Kind: "completion", State: "Pending" }).Select(s => s.Id))
            .Distinct(StringComparer.Ordinal);
        var candidates = new List<(string Id, ReadyContext? Context)>();
        var legacySources = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var ready = await ReadReadyAsync(snapshot, id, ct);
            if (ready is not null)
            {
                var sendKey = CloudTelegramRecords.DeliveryKey(ready.Origin.BotId, id);
                var row = await snapshot.GetAsync<CloudTelegramDelivery>(sendKey, ct);
                if (!hints.Contains(id) && (row is not null && (ready.Receipt is not null || row.State != "Pending") ||
                    ready.Receipt is null && row is null)) continue;
                if (ready.Receipt is null && await snapshot.GetAsync<LegacyReady>(LegacyReadyKey(ready.Origin), ct) is null)
                    legacySources[ready.Origin.SourceUniqueId] = ready.Origin.BotId;
                else if (!hints.Contains(id) && row is not null) continue;
            }
            else if (!hints.Contains(id)) continue;
            candidates.Add((id, ready));
        }

        // Legacy work needs an actual committed hint or outbox row. History can rule out a later
        // notification, but an old snapshot alone never creates one.
        var firstLegacy = new Dictionary<string, Guid>(StringComparer.Ordinal);
        if (legacySources.Count != 0)
        {
            var spent = sends.Where(s => s.Kind == "completion" && s.State is "Sending" or "Sent" or "Uncertain" or "Denied")
                .Select(s => (s.BotId, s.Id)).ToHashSet();
            var history = await snapshot.ListAsync<CloudCompletionRecord>("completion:", ct);
            Task<HashSet<Guid>?>? archivedAttempts = null;
            static long Second(CloudCompletionRecord c) => c.CreatedAtUtc.Ticks / TimeSpan.TicksPerSecond;
            foreach (var group in history.Where(c => c.SourceUniqueId is { } source && legacySources.ContainsKey(source) && IsReady(c))
                         .GroupBy(c => c.SourceUniqueId!, StringComparer.Ordinal))
            {
                // A different historical attempt may already have reached Telegram while the first waited.
                if (group.Select(c => c.TopicId).Distinct().Skip(1).Any() ||
                    group.Any(c => spent.Contains((legacySources[group.Key], c.AttemptId.ToString("D"))))) continue;
                var second = group.Min(Second);
                var first = group.Where(c => Second(c) == second).ToArray();
                HashSet<Guid>? imported = null;
                if (first.Length > 1)
                {
                    // Imported records preserve microsecond chronology. Their Inbox revisions were filled from the
                    // Topic at import, not captured at completion. The archive identifies those attempts.
                    archivedAttempts ??= ArchivedAttemptIdsAsync(snapshot, ct);
                    imported = await archivedAttempts;
                    if (imported is null) continue;
                    if (first.All(c => imported.Contains(c.AttemptId)))
                    {
                        var earliest = first.Min(c => c.CreatedAtUtc);
                        first = first.Where(c => c.CreatedAtUtc == earliest).ToArray();
                        // Equal archive timestamps do not prove which report was first, even for two Review revisions.
                        if (first.Length != 1) continue;
                    }
                }
                if (first.Length == 1) firstLegacy[group.Key] = first[0].AttemptId;
                else if (first.All(c => c.TopicRevision > 0 && (c.FinalFolder == SystemFolder.Review && c.ReviewToken is not null || !imported!.Contains(c.AttemptId))))
                {
                    // Storage timestamps in the same second are estimates. Only an actual, unique
                    // completion revision can break the tie; a GUID cannot authorize a remote send.
                    var ordered = first.OrderBy(c => c.TopicRevision).ToArray();
                    if (ordered[0].TopicRevision < ordered[1].TopicRevision) firstLegacy[group.Key] = ordered[0].AttemptId;
                }
            }
        }
        foreach (var (id, observed) in candidates)
        {
            var hintKey = CompletionSignalPrefix + id;
            await workspace.MutateAsync(async (tx, token) =>
            {
                var ready = await ReadReadyAsync(tx, id, token);
                if (ready is null) { tx.Delete(hintKey); return false; }
                if (observed is null || ready.Completion != observed.Completion || ready.Origin != observed.Origin) return false;
                var origin = ready.Origin;
                var attempt = ready.Completion.AttemptId;
                var sendKey = CloudTelegramRecords.DeliveryKey(origin.BotId, id);
                var row = await tx.GetAsync<CloudTelegramDelivery>(sendKey, token);
                if (row is not null && (row.Id != id || row.Kind != "completion" || !CloudTelegramRecords.MatchesOrigin(row, origin)))
                { tx.Delete(hintKey); return false; }
                if (ready.Receipt is { } receipt)
                {
                    if (receipt.ReadyAttemptId != attempt || receipt.State == "Denied") { tx.Delete(hintKey); return false; }
                }
                else
                {
                    var legacyKey = LegacyReadyKey(origin);
                    var bound = await tx.GetAsync<LegacyReady>(legacyKey, token);
                    if (bound is not null ? bound.AttemptId != attempt : firstLegacy.GetValueOrDefault(origin.SourceUniqueId) != attempt)
                    { tx.Delete(hintKey); return false; }
                    // A legacy slot is not durable send intent by itself. Never recreate a missing row
                    // from history or reuse the slot for a later attempt.
                    if (row is null && (await tx.GetAsync<CloudWorkSignal>(hintKey, token) is not { Kind: "delivery" } hint || hint.Id != id))
                    { tx.Delete(hintKey); return false; }
                    if (bound is null) tx.Set(legacyKey, new LegacyReady(attempt));
                }
                if (row is null)
                {
                    var completion = ready.Completion;
                    row = new(id, origin.BotId, "completion", origin.ChatId, origin.SenderId, origin.InternalUser,
                        TelegramNotifications.Format(completion.Title, completion.FinalFolder.ToString()), null, tx.UtcNow)
                    { SourceUniqueId = origin.SourceUniqueId };
                    tx.Set(sendKey, row);
                }
                await SignalSendAsync(tx, row, await tx.GetAsync<CloudTelegramPacing>("telegram-pacing:" + origin.BotId, token), token, ready.Receipt);
                return true;
            }, ct);
        }
        return candidates.Count != 0;
    }
    public static async Task ReconcileAsync(AzureWorkspace workspace, CancellationToken ct = default)
    {
        // All historical enumeration/payload reads use a pinned immutable manifest OUTSIDE the 15s
        // write lease. Each repair revalidates only its exact work record and a bounded set of links.
        var snapshot = await workspace.ReadAsync(ct);
        var sends = await snapshot.ListAsync<CloudTelegramDelivery>("telegram-send:", ct);
        if (await RecoverReadyIntentsAsync(workspace, snapshot, sends, ct))
        {
            snapshot = await workspace.ReadAsync(ct);
            sends = await snapshot.ListAsync<CloudTelegramDelivery>("telegram-send:", ct);
        }
        foreach (var key in snapshot.Keys("telegram-source:"))
        {
            var source = (await snapshot.GetAsync<CloudTelegramSource>(key, ct))!;
            var expired = source.State == "Working" && (source.LeaseUntilUtc is null || source.LeaseUntilUtc <= snapshot.UtcNowLowerBound);
            var due = source.State == "Working" ? source.LeaseUntilUtc ?? source.CreatedAtUtc : source.State == "Pending" ? source.RetryAtUtc ?? source.CreatedAtUtc : (DateTime?)null;
            if (!expired && await SignalMatches(snapshot, key, due, ct)) continue;
            await workspace.MutateAsync(async (tx, token) =>
            {
                var row = await tx.GetAsync<CloudTelegramSource>(key, token);
                if (row is null) { tx.Delete(SignalKey(key)); return false; }
                if (row.State == "Working" && (row.LeaseUntilUtc is null || row.LeaseUntilUtc <= tx.UtcNowLowerBound))
                {
                    row = row with { State = "Pending", Owner = null, LeaseUntilUtc = null };
                    tx.Set(key, row);
                }
                SignalSource(tx, row); return true;
            }, ct);
        }
        foreach (var key in snapshot.Keys("telegram-update:"))
        {
            var update = (await snapshot.GetAsync<CloudTelegramUpdate>(key, ct))!;
            string? sourceKey = null;
            if (update.Outcome is null)
                try { sourceKey = UpdateSourceKey(update); } catch (JsonException) { }
            var source = sourceKey is null ? null : await snapshot.GetAsync<CloudTelegramSource>(sourceKey, ct);
            var finished = source is { State: "Done" or "Denied" or "Uncertain", Outcome: not null };
            if (!finished && await SignalMatches(snapshot, key, update.Outcome is null ? UpdateDue(update, source) : null, ct)) continue;
            await workspace.MutateAsync(async (tx, token) =>
            {
                var row = await tx.GetAsync<CloudTelegramUpdate>(key, token);
                if (row is null) { tx.Delete(SignalKey(key)); return false; }
                var currentSource = sourceKey is null ? null : await tx.GetAsync<CloudTelegramSource>(sourceKey, token);
                if (row.Outcome is null && currentSource is { State: "Done" or "Denied" or "Uncertain", Outcome: not null })
                {
                    row = row with { Outcome = currentSource.Outcome, RetryAtUtc = null }; tx.Set(key, row);
                }
                SignalUpdate(tx, key, row, UpdateDue(row, currentSource)); return true;
            }, ct);
        }
        foreach (var (key, send) in snapshot.Keys("telegram-send:").Zip(sends))
        {
            var paceKey = "telegram-pacing:" + send.BotId;
            var pace = await snapshot.GetAsync<CloudTelegramPacing>(paceKey, ct);
            var expired = send.State == "Sending" && (send.LeaseUntilUtc is null || send.LeaseUntilUtc <= snapshot.UtcNowLowerBound);
            var pendingReady = send is { Kind: "completion", State: "Pending" };
            var ready = pendingReady ? await BoundReadyAsync(snapshot, send, ct) : null;
            var retire = send.State == "Pending" && (send.Kind is "query" or "clarification" || pendingReady && (ready is null || ready.Receipt?.State == "Denied"));
            if (!expired && !retire && await SignalMatches(snapshot, key, SendDue(send, pace, ready?.Receipt), ct) &&
                (send.Kind != "completion" || !snapshot.Keys(CompletionSignalPrefix + send.Id).Contains(CompletionSignalPrefix + send.Id, StringComparer.Ordinal))) continue;
            await workspace.MutateAsync(async (tx, token) =>
            {
                var row = await tx.GetAsync<CloudTelegramDelivery>(key, token);
                if (row is null) { tx.Delete(SignalKey(key)); return false; }
                var currentPace = await tx.GetAsync<CloudTelegramPacing>(paceKey, token);
                ReadyContext? currentReady = null;
                if (row.State == "Sending" && (row.LeaseUntilUtc is null || row.LeaseUntilUtc <= tx.UtcNowLowerBound))
                {
                    var owner = row.Owner;
                    row = row with { State = "Uncertain", Owner = null, LeaseUntilUtc = null, RetryAtUtc = null, Diagnostic = "remote-outcome-unknown" };
                    tx.Set(key, row);
                    if (owner is not null && currentPace?.Owner == owner)
                    { currentPace = new(tx.UtcNow.AddSeconds(1)); tx.Set(paceKey, currentPace); }
                    await SignalReceiptReadyAsync(tx, row, currentPace, token);
                }
                else if (row.State == "Pending")
                {
                    if (row.Kind == "completion") currentReady = await BoundReadyAsync(tx, row, token);
                    var diagnostic = row.Kind is "query" or "clarification" ? "obsolete-delivery" :
                        row.Kind == "completion" && currentReady is null ? "completion-binding-mismatch" :
                        currentReady?.Receipt?.State == "Denied" ? "sender-no-longer-authorized" : null;
                    if (diagnostic is not null)
                    {
                        row = row with { State = diagnostic == "sender-no-longer-authorized" ? "Denied" : "Rejected", Diagnostic = diagnostic, RetryAtUtc = null };
                        tx.Set(key, row);
                    }
                }
                await SignalSendAsync(tx, row, currentPace, token, currentReady?.Receipt);
                return true;
            }, ct);
        }
        foreach (var key in snapshot.Keys("telegram-media:"))
        {
            var media = (await snapshot.GetAsync<CloudTelegramMediaRecord>(key, ct))!;
            if (!media.Available || media.CreatedAtUtc.AddHours(24) > snapshot.UtcNowLowerBound) continue;
            await workspace.MutateAsync(async (tx, token) =>
            {
                var row = await tx.GetAsync<CloudTelegramMediaRecord>(key, token);
                if (row is { Available: true } && row.CreatedAtUtc.AddHours(24) <= tx.UtcNowLowerBound)
                    tx.Set(key, row with { Available = false, State = "Expired" });
                return true;
            }, ct);
        }
        foreach (var key in snapshot.Keys("signal:telegram:"))
        {
            var target = key["signal:telegram:".Length..];
            if (!target.StartsWith("telegram-update:", StringComparison.Ordinal) && !target.StartsWith("telegram-source:", StringComparison.Ordinal) &&
                !target.StartsWith("telegram-send:", StringComparison.Ordinal)) continue;
            if (snapshot.Keys(target).Contains(target, StringComparer.Ordinal)) continue;
            await workspace.MutateAsync(async (tx, token) =>
            {
                if (!tx.Keys(target).Contains(target, StringComparer.Ordinal)) tx.Delete(key);
                await Task.CompletedTask; return true;
            }, ct);
        }
        // Legacy bot-wide hints are redundant only after every pinned record has its own durable intent.
        // New admission never writes these keys, so a concurrent new update cannot be erased here.
        foreach (var key in snapshot.Keys("signal:telegram:").Where(k => long.TryParse(k["signal:telegram:".Length..], out _)))
            await workspace.MutateAsync(async (tx, token) => { tx.Delete(key); await Task.CompletedTask; return true; }, ct);
    }
}
