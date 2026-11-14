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
    internal static void SignalSend(WorkspaceTransaction tx, CloudTelegramDelivery row, CloudTelegramPacing? pace)
    {
        var key = CloudTelegramRecords.DeliveryKey(row.BotId, row.Id);
        Signal(tx, key, SendDue(row, pace));
        // Transfer only this completion's transport hint to its own durable send intent.
        if (row.Kind == "completion") tx.Delete("signal:delivery:" + row.Id);
    }
    private static DateTime? SendDue(CloudTelegramDelivery row, CloudTelegramPacing? pace)
    {
        if (row.State == "Sending") return row.LeaseUntilUtc ?? row.CreatedAtUtc;
        if (row.State != "Pending") return null;
        var due = row.RetryAtUtc ?? row.CreatedAtUtc;
        if (pace is not null)
        {
            if (pace.NotBeforeUtc > due) due = pace.NotBeforeUtc;
            if (pace.Owner is not null && pace.LeaseUntilUtc > due) due = pace.LeaseUntilUtc.Value;
        }
        return due;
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
    public static async Task ReconcileAsync(AzureWorkspace workspace, CancellationToken ct = default)
    {
        // All historical enumeration/payload reads use a pinned immutable manifest OUTSIDE the 15s
        // write lease. Each repair revalidates only its exact work record and a bounded set of links.
        var snapshot = await workspace.ReadAsync(ct);
        foreach (var key in snapshot.Keys("completion:"))
        {
            var completion = (await snapshot.GetAsync<CloudCompletionRecord>(key, ct))!;
            if (completion.SourceUniqueId is null) continue;
            var originKey = CloudTelegramRecords.OriginKey(completion.SourceUniqueId);
            var origin = await snapshot.GetAsync<CloudTelegramOrigin>(originKey, ct);
            if (origin is null || origin.SourceUniqueId != completion.SourceUniqueId) continue;
            var id = completion.AttemptId.ToString("D");
            var sendKey = CloudTelegramRecords.DeliveryKey(origin.BotId, id);
            if (snapshot.Keys(sendKey).Contains(sendKey, StringComparer.Ordinal)) continue;
            await workspace.MutateAsync(async (tx, token) =>
            {
                var current = await tx.GetAsync<CloudCompletionRecord>(key, token);
                var sender = await tx.GetAsync<CloudTelegramOrigin>(originKey, token);
                if (current != completion || sender != origin) return false;
                var row = await tx.GetAsync<CloudTelegramDelivery>(sendKey, token);
                if (row is null)
                {
                    row = new(id, origin.BotId, "completion", origin.ChatId, origin.SenderId, origin.InternalUser,
                        TelegramNotifications.Format(completion.Title, completion.FinalFolder.ToString()),
                        completion.FinalFolder == SystemFolder.Review ? completion.ReviewToken : null, tx.UtcNow);
                    tx.Set(sendKey, row);
                }
                SignalSend(tx, row, await tx.GetAsync<CloudTelegramPacing>("telegram-pacing:" + origin.BotId, token));
                return true;
            }, ct);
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
        foreach (var key in snapshot.Keys("telegram-send:"))
        {
            var send = (await snapshot.GetAsync<CloudTelegramDelivery>(key, ct))!;
            var paceKey = "telegram-pacing:" + send.BotId;
            var pace = await snapshot.GetAsync<CloudTelegramPacing>(paceKey, ct);
            var expired = send.State == "Sending" && (send.LeaseUntilUtc is null || send.LeaseUntilUtc <= snapshot.UtcNowLowerBound);
            if (!expired && await SignalMatches(snapshot, key, SendDue(send, pace), ct) &&
                (send.Kind != "completion" || !snapshot.Keys("signal:delivery:" + send.Id).Contains("signal:delivery:" + send.Id, StringComparer.Ordinal))) continue;
            await workspace.MutateAsync(async (tx, token) =>
            {
                var row = await tx.GetAsync<CloudTelegramDelivery>(key, token);
                if (row is null) { tx.Delete(SignalKey(key)); return false; }
                var currentPace = await tx.GetAsync<CloudTelegramPacing>(paceKey, token);
                if (row.State == "Sending" && (row.LeaseUntilUtc is null || row.LeaseUntilUtc <= tx.UtcNowLowerBound))
                {
                    var owner = row.Owner;
                    row = row with { State = "Uncertain", Owner = null, LeaseUntilUtc = null, RetryAtUtc = null, Diagnostic = "remote-outcome-unknown" };
                    tx.Set(key, row);
                    if (owner is not null && currentPace?.Owner == owner)
                    { currentPace = new(tx.UtcNow.AddSeconds(1)); tx.Set(paceKey, currentPace); }
                }
                SignalSend(tx, row, currentPace); return true;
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
