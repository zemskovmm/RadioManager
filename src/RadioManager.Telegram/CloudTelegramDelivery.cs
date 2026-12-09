using RadioManager.Backend;
using RadioManager.Storage;

namespace RadioManager.Telegram;

public sealed record CloudTelegramPacing(DateTime NotBeforeUtc, string? Owner = null, DateTime? LeaseUntilUtc = null);
public sealed partial class CloudTelegramRuntime
{
    private static readonly TimeSpan ShortPacingWindow = TimeSpan.FromSeconds(3);
    private string PacingKey => "telegram-pacing:" + BotId;
    private string SendSignalPrefix => "signal:telegram:" + SendPrefix;
    private sealed record Dispatch(CloudTelegramDelivery Row, string Text, long ReplyTo);

    public Task ReconcileAsync(CancellationToken ct = default) => CloudTelegramRecovery.ReconcileAsync(workspace, ct);

    private async Task<List<CloudTelegramDelivery>> ReadPendingSendsAsync(WorkspaceSnapshot snapshot, CancellationToken ct, bool receiptsOnly = false)
    {
        var pending = new List<CloudTelegramDelivery>();
        foreach (var signalKey in snapshot.Keys(SendSignalPrefix))
        {
            ct.ThrowIfCancellationRequested();
            if (await snapshot.GetAsync<CloudTelegramDelivery>(signalKey["signal:telegram:".Length..], ct) is { State: "Pending" } row &&
                row.BotId == BotId && signalKey == CloudTelegramRecovery.SignalKey(CloudTelegramRecords.DeliveryKey(BotId, row.Id)) &&
                (!receiptsOnly || row.Kind == "accepted")) pending.Add(row);
        }
        return pending;
    }

    public async Task DrainReceiptsDuringPreparationAsync(CancellationToken scheduling, CancellationToken ct)
    {
        int? remaining = null;
        do
        {
            var snapshot = await workspace.ReadAsync(scheduling);
            var receipts = await ReadPendingSendsAsync(snapshot, scheduling, receiptsOnly: true);
            if (receipts.Count == 0) return; // A later arrival has its own durable wake.
            remaining ??= receipts.Count;

            var due = receipts.Min(row => row.RetryAtUtc ?? DateTime.MinValue);
            if (await snapshot.GetAsync<CloudTelegramPacing>(PacingKey, scheduling) is { } pace)
            {
                if (pace.NotBeforeUtc > due) due = pace.NotBeforeUtc;
                if (pace.Owner is not null && pace.LeaseUntilUtc > due) due = pace.LeaseUntilUtc.Value;
            }
            var delay = due - snapshot.UtcNowLowerBound;
            if (delay > TimeSpan.Zero)
                // Wait for this committed deadline, not for new work. Server Date has one-second resolution.
                await Task.Delay(delay + TimeSpan.FromSeconds(1), scheduling);

            // The transaction rechecks retry, authorization and pacing after the wait. Count a
            // lost race against the entry budget too; no timer loop survives this preparation.
            var dispatch = await ClaimSendAsync(receipts, prioritizeReceipts: true, ct, scheduling);
            if (dispatch is not null && await SendClaimedAsync(dispatch, ct) is null) return;
        } while (--remaining > 0);
    }

    private async Task<Dispatch?> ClaimSendAsync(CancellationToken ct, bool waitForPacing)
    {
        var snapshot = await workspace.ReadAsync(ct);
        var pending = (await ReadPendingSendsAsync(snapshot, ct))
            .Where(row => row.RetryAtUtc is null || row.RetryAtUtc <= snapshot.UtcNowLowerBound).ToArray();
        if (waitForPacing && pending.Length > 0 && await snapshot.GetAsync<CloudTelegramPacing>(PacingKey, ct) is { Owner: null } previous)
        {
            var wait = previous.NotBeforeUtc - snapshot.UtcNowLowerBound;
            if (wait > TimeSpan.Zero && wait <= ShortPacingWindow)
                // One bounded wait for the ordinary bot pace; a fresh request's HTTP Date can round down by a second.
                await Task.Delay(wait + TimeSpan.FromSeconds(1), ct);
        }
        return await ClaimSendAsync(pending, waitForPacing, ct);
    }

    private async Task<Dispatch?> ClaimSendAsync(IEnumerable<CloudTelegramDelivery> pending, bool prioritizeReceipts, CancellationToken ct,
        CancellationToken scheduling = default)
    {
        // A rejected send rejoins at its retry deadline rather than jumping ahead of already waiting work.
        foreach (var candidate in pending.OrderBy(d => prioritizeReceipts && d.Kind == "accepted" ? 0 : 1)
                     .ThenBy(d => d.RetryAtUtc ?? d.CreatedAtUtc)
                     .ThenBy(d => d.CreatedAtUtc).ThenBy(d => d.Id, StringComparer.Ordinal).Take(100))
        {
            scheduling.ThrowIfCancellationRequested();
            var claimed = await workspace.MutateAsync<Dispatch?>(async (tx, token) =>
            {
                scheduling.ThrowIfCancellationRequested();
                var key = CloudTelegramRecords.DeliveryKey(BotId, candidate.Id);
                var row = await tx.GetAsync<CloudTelegramDelivery>(key, token);
                if (row is not { State: "Pending" } || row.Id != candidate.Id || row.Kind != candidate.Kind || row.BotId != BotId || row.RetryAtUtc > tx.UtcNowLowerBound) return null;
                var pace = await tx.GetAsync<CloudTelegramPacing>(PacingKey, token);
                async Task<Dispatch?> StopAsync(string state, string diagnostic)
                {
                    var stopped = row with { State = state, Diagnostic = diagnostic, RetryAtUtc = null };
                    tx.Set(key, stopped); await CloudTelegramRecovery.SignalSendAsync(tx, stopped, pace, token);
                    await CloudTelegramRecovery.SignalReceiptReadyAsync(tx, stopped, pace, token);
                    return null;
                }

                string text; long replyTo; CloudTelegramDelivery? receipt = null;
                switch (row.Kind)
                {
                    case "accepted":
                        var origin = row.SourceUniqueId is { } source
                            ? await CloudTelegramRecords.BoundOriginAsync(tx, source, null, token) : null;
                        if (origin is null || !CloudTelegramRecords.MatchesOrigin(row, origin) ||
                            row.Id != CloudTelegramRecords.AcceptedId(BotId, origin.ChatId, origin.MessageId))
                            return await StopAsync("Rejected", "acceptance-origin-mismatch");
                        text = TelegramSubmission.Accepted;
                        replyTo = origin.MessageId;
                        break;
                    case "completion":
                        var ready = await CloudTelegramRecovery.BoundReadyAsync(tx, row, token);
                        if (ready is null) return await StopAsync("Rejected", "completion-binding-mismatch");
                        receipt = ready.Receipt;
                        if (receipt?.State == "Denied") return await StopAsync("Denied", "sender-no-longer-authorized");
                        var completion = ready.Completion;
                        text = TelegramSubmission.Ready(completion.Title, completion.FinalFolder.ToString(), completion.TopicId, options.PublicOrigin);
                        replyTo = ready.Origin.MessageId;
                        break;
                    default:
                        return await StopAsync("Rejected", "obsolete-delivery");
                }
                if (!await access.IsCurrentAsync(row.SenderId, row.InternalUser, token))
                {
                    if (receipt is { State: "Pending" })
                    {
                        var denied = receipt with { State = "Denied", Diagnostic = "sender-no-longer-authorized", RetryAtUtc = null };
                        tx.Set(CloudTelegramRecords.DeliveryKey(denied.BotId, denied.Id), denied);
                        await CloudTelegramRecovery.SignalSendAsync(tx, denied, pace, token);
                    }
                    return await StopAsync("Denied", "sender-no-longer-authorized");
                }

                if (receipt?.State is "Pending" or "Sending" ||
                    pace is not null && (pace.NotBeforeUtc > tx.UtcNowLowerBound || pace.Owner is not null && pace.LeaseUntilUtc > tx.UtcNowLowerBound))
                { await CloudTelegramRecovery.SignalSendAsync(tx, row, pace, token, receipt); return null; }
                scheduling.ThrowIfCancellationRequested();
                // Retire any previously queued token before this plain send can acquire a response binding.
                var owned = row with { State = "Sending", Token = null, Owner = Guid.NewGuid().ToString("N"), LeaseUntilUtc = tx.UtcNow.AddMinutes(2), RetryAtUtc = null };
                tx.Set(key, owned);
                pace = new(tx.UtcNow.AddSeconds(1), owned.Owner, owned.LeaseUntilUtc); tx.Set(PacingKey, pace);
                await CloudTelegramRecovery.SignalSendAsync(tx, owned, pace, token);
                await CloudTelegramRecovery.SignalReceiptReadyAsync(tx, owned, pace, token);
                return new Dispatch(owned, text, replyTo);
            }, ct);
            if (claimed is not null) return claimed;
        }
        return null;
    }
    private async Task DrainSendsAsync(CancellationToken ct, bool waitForPacing)
    {
        // A committed intake batch can outnumber the ordinary five-send pass. A paced pass
        // has one slot per retained signal at entry and the worker's fixed wall-clock budget.
        var limit = waitForPacing ? (await workspace.ReadAsync(ct)).Keys(SendSignalPrefix).Count() : 5;
        for (var i = 0; i < limit; i++)
        {
            ct.ThrowIfCancellationRequested(); var dispatch = await ClaimSendAsync(ct, waitForPacing); if (dispatch is null) return;
            if (await SendClaimedAsync(dispatch, ct) is null or { State: "Pending" }) return;
            if (!waitForPacing && i < 4) await Task.Delay(TimeSpan.FromSeconds(1.1), ct);
        }
    }

    private async Task<CloudTelegramSendResult?> SendClaimedAsync(Dispatch dispatch, CancellationToken ct)
    {
        var claimed = dispatch.Row;
        var key = CloudTelegramRecords.DeliveryKey(BotId, claimed.Id);
        // The send intent is durable. Any cancellation/crash beyond this point is conservatively uncertain.
        var live = await workspace.ReadAsync(ct);
        if (await live.GetAsync<CloudTelegramDelivery>(key, ct) is not { State: "Sending" } active || active.Owner != claimed.Owner)
            return null;
        var authorized = await access.IsCurrentAsync(claimed.SenderId, claimed.InternalUser, ct);
        // Do not start a send that cannot finish within its existing 40s call/20s settlement budget.
        if (authorized && (active.LeaseUntilUtc is not DateTime deadline || deadline <= live.UtcNow.AddSeconds(60))) return null;
        var result = authorized ? await api.Send(claimed.ChatId, dispatch.Text, ct, replyTo: dispatch.ReplyTo)
            : new CloudTelegramSendResult("Denied", "sender-no-longer-authorized");
        using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await workspace.MutateAsync(async (tx, token) =>
        {
            var row = await tx.GetAsync<CloudTelegramDelivery>(key, token);
            if (row is not { State: "Sending" } || row.Owner != claimed.Owner || row.LeaseUntilUtc is not DateTime until || until <= tx.UtcNowLowerBound) throw new WorkspaceLeaseExpiredException();
            await tx.FenceAsync(until, token);
            var now = tx.UtcNow;
            row = row with { State = result.State, Diagnostic = result.Diagnostic, ResponseMessageId = result.MessageId, ResponseChatId = result.ChatId,
                Owner = null, LeaseUntilUtc = null, RetryAtUtc = result.DelaySeconds > 0 ? now.AddSeconds(result.DelaySeconds) : null };
            tx.Set(key, row);
            var next = now.AddSeconds(Math.Max(1, result.DelaySeconds));
            var pace = await tx.GetAsync<CloudTelegramPacing>(PacingKey, token);
            if (pace?.Owner == claimed.Owner) { pace = new(next); tx.Set(PacingKey, pace); }
            await CloudTelegramRecovery.SignalSendAsync(tx, row, pace, token);
            await CloudTelegramRecovery.SignalReceiptReadyAsync(tx, row, pace, token);
            return true;
        }, persist.Token);
        return result;
    }
}
