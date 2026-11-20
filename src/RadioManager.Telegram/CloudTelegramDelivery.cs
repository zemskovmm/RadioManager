using RadioManager.Backend;
using RadioManager.Storage;

namespace RadioManager.Telegram;

public sealed record CloudTelegramPacing(DateTime NotBeforeUtc, string? Owner = null, DateTime? LeaseUntilUtc = null);
public sealed partial class CloudTelegramRuntime
{
    private string PacingKey => "telegram-pacing:" + BotId;
    private static string SourceDeliveryId(CloudTelegramSource source, string kind) => kind + "~" + CloudTelegramRecords.Hash(source.Key);
    private Task<bool> AddSourceDeliveryAsync(CloudTelegramSource source, string kind, string text, string? token, CancellationToken ct)
        => workspace.MutateAsync(async (tx, stop) =>
        {
            await RequireOwnerAsync(tx, source, stop);
            var id = SourceDeliveryId(source, kind); var key = CloudTelegramRecords.DeliveryKey(BotId, id);
            var row = await tx.GetAsync<CloudTelegramDelivery>(key, stop);
            if (row is null)
            {
                row = new(id, BotId, kind, source.ChatId, source.SenderId, source.InternalUser, text, token, tx.UtcNow);
                tx.Set(key, row);
            }
            CloudTelegramRecovery.SignalSend(tx, row, await tx.GetAsync<CloudTelegramPacing>(PacingKey, stop)); return true;
        }, ct);
    public Task ReconcileAsync(CancellationToken ct = default) => CloudTelegramRecovery.ReconcileAsync(workspace, ct);
    private async Task<CloudTelegramDelivery?> ClaimSendAsync(CancellationToken ct)
    {
        var snapshot = await workspace.ReadAsync(ct);
        var pending = new List<CloudTelegramDelivery>();
        foreach (var signal in snapshot.Keys("signal:telegram:" + SendPrefix))
            if (await snapshot.GetAsync<CloudTelegramDelivery>(signal["signal:telegram:".Length..], ct) is { State: "Pending" } row &&
                (row.RetryAtUtc is null || row.RetryAtUtc <= snapshot.UtcNowLowerBound)) pending.Add(row);
        foreach (var candidate in pending.OrderBy(d => d.CreatedAtUtc).ThenBy(d => d.Id, StringComparer.Ordinal).Take(100))
        {
            // Tokens are opaque and the shared delivery schema has no source pointer. Resolve the
            // historical lookup on the pinned read, then revalidate only that exact source under lease.
            var sourceKey = candidate.Kind == "clarification"
                ? (await snapshot.ListAsync<CloudTelegramSource>(SourcePrefix, ct)).SingleOrDefault(s => s.Token == candidate.Token)?.Key : null;
            var claimed = await workspace.MutateAsync<CloudTelegramDelivery?>(async (tx, token) =>
            {
                var key = CloudTelegramRecords.DeliveryKey(BotId, candidate.Id);
                var row = await tx.GetAsync<CloudTelegramDelivery>(key, token);
                if (row is not { State: "Pending" } || row.RetryAtUtc > tx.UtcNowLowerBound) return null;
                var pace = await tx.GetAsync<CloudTelegramPacing>(PacingKey, token);
                if (!await access.IsCurrentAsync(row.SenderId, row.InternalUser, token))
                {
                    row = row with { State = "Denied", Diagnostic = "sender-no-longer-authorized", RetryAtUtc = null };
                    tx.Set(key, row); CloudTelegramRecovery.SignalSend(tx, row, pace); return null;
                }
                if (row.Kind == "clarification")
                {
                    var source = sourceKey is null ? null : await tx.GetAsync<CloudTelegramSource>(sourceKey, token);
                    if (source is null || source.Token != row.Token || source.CreatedAtUtc.AddHours(24) <= tx.UtcNowLowerBound || source.Decision is not null)
                    {
                        row = row with { State = "Rejected", Diagnostic = "clarification-expired", RetryAtUtc = null };
                        tx.Set(key, row); CloudTelegramRecovery.SignalSend(tx, row, pace); return null;
                    }
                }
                if (pace is not null && (pace.NotBeforeUtc > tx.UtcNowLowerBound || pace.Owner is not null && pace.LeaseUntilUtc > tx.UtcNowLowerBound))
                { CloudTelegramRecovery.SignalSend(tx, row, pace); return null; }
                var owned = row with { State = "Sending", Owner = Guid.NewGuid().ToString("N"), LeaseUntilUtc = tx.UtcNowLowerBound.AddMinutes(2), RetryAtUtc = null };
                tx.Set(key, owned);
                pace = new(tx.UtcNow.AddSeconds(1), owned.Owner, owned.LeaseUntilUtc); tx.Set(PacingKey, pace);
                CloudTelegramRecovery.SignalSend(tx, owned, pace); return owned;
            }, ct);
            if (claimed is not null) return claimed;
        }
        return null;
    }
    private async Task DrainSendsAsync(CancellationToken ct)
    {
        for (var i = 0; i < 5; i++)
        {
            ct.ThrowIfCancellationRequested(); var claimed = await ClaimSendAsync(ct); if (claimed is null) return;
            // The send intent is durable. Any cancellation/crash beyond this point is conservatively uncertain.
            var result = !await access.IsCurrentAsync(claimed.SenderId, claimed.InternalUser, ct)
                ? new CloudTelegramSendResult("Denied", "sender-no-longer-authorized")
                : await api.Send(claimed.ChatId, claimed.Text, ct, claimed.Token, clarification: claimed.Kind == "clarification",
                    timeout: claimed.Kind == "query" ? TimeSpan.FromSeconds(5) : null);
            using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await workspace.MutateAsync(async (tx, token) =>
            {
                var key = CloudTelegramRecords.DeliveryKey(BotId, claimed.Id); var row = await tx.GetAsync<CloudTelegramDelivery>(key, token);
                if (row is not { State: "Sending" } || row.Owner != claimed.Owner || row.LeaseUntilUtc is not DateTime until || until <= tx.UtcNowLowerBound) throw new WorkspaceLeaseExpiredException();
                await tx.FenceAsync(until, token);
                row = row with { State = result.State, Diagnostic = result.Diagnostic, ResponseMessageId = result.MessageId, ResponseChatId = result.ChatId,
                    Owner = null, LeaseUntilUtc = null, RetryAtUtc = result.DelaySeconds > 0 ? tx.UtcNow.AddSeconds(result.DelaySeconds) : null };
                tx.Set(key, row);
                var next = tx.UtcNow.AddSeconds(Math.Max(1, result.DelaySeconds));
                var pace = await tx.GetAsync<CloudTelegramPacing>(PacingKey, token);
                if (pace?.Owner == claimed.Owner) { pace = new(next); tx.Set(PacingKey, pace); }
                CloudTelegramRecovery.SignalSend(tx, row, pace); return true;
            }, persist.Token);
            if (result.State == "Pending") return;
            if (i < 4) await Task.Delay(TimeSpan.FromSeconds(1.1), ct);
        }
    }
}
