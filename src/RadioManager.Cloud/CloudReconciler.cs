using System.Security.Cryptography;
using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;

namespace RadioManager.Cloud;

public sealed record CloudVectorProgress(string ObservedContentIdentity, string? CompletedContentIdentity, bool? Enabled, string? RepresentationIdentity = null);
public sealed record CloudReconcileResult(int PreparationRows, bool NotificationSent);

// No bot, HTTP inference client, private model configuration or runtime provisioning belongs here.
public sealed class CloudReconciler(AzureWorkspace workspace, int batchSize = 100, string? vectorConfiguration = null)
{
    private sealed record Cursor(string LastKey);
    private sealed record ScheduledWake(DateTime DueAtUtc);
    private sealed record DesiredVectors(bool Enabled, string Configuration);
    private readonly DesiredVectors? desiredVectors = ParseVectorConfiguration(vectorConfiguration);
    public const string VectorProgressKey = "cloud-vector-progress";
    public const string VectorSignalKey = "signal:vector:workspace";
    private const string CursorKey = "cloud-prepare-reconcile-cursor";
    private const string VectorConfigurationKey = "cloud-vector-configuration";

    private static DesiredVectors? ParseVectorConfiguration(string? value)
    {
        if (value is null) return null;
        var parts = value.Split(':');
        if (parts.Length != 2 || parts[0] is not ("enabled" or "disabled") || !Guid.TryParseExact(parts[1], "D", out _))
            throw new ArgumentException("CloudConfigurationInvalid");
        return new(parts[0] == "enabled", value);
    }

    public async Task<CloudReconcileResult> ReconcileAsync(CancellationToken ct = default, bool scheduleFuture = false)
    {
        if (batchSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(batchSize));
        await CloudTelegramRecovery.ReconcileAsync(workspace, ct);
        await PruneMalformedCompletionSignalsAsync(ct);
        var repaired = await RepairPreparationAsync(ct);
        await RepairVectorIntentAsync(ct);
        return new(repaired, await ScheduleAsync(scheduleFuture, ct));
    }

    public Task<int> RepairPreparationAsync(CancellationToken ct = default) => workspace.MutateAsync(async (tx, token) =>
    {
        var cursor = await tx.GetAsync<Cursor>(CursorKey, token);
        // Include orphaned signals as well as current locations; bounded circular coverage cannot starve later identities.
        var ids = tx.Keys("location:").Select(k => k["location:".Length..])
            .Concat(tx.Keys("signal:prepare:").Select(k => k["signal:prepare:".Length..])).Distinct(StringComparer.Ordinal)
            .OrderBy(k => cursor is null || string.CompareOrdinal(k, cursor.LastKey) > 0 ? 0 : 1)
            .ThenBy(k => k, StringComparer.Ordinal).Take(batchSize).ToArray();
        foreach (var id in ids)
        {
            var key = "signal:prepare:" + id;
            var signal = await tx.GetAsync<CloudWorkSignal>(key, token);
            if (!Guid.TryParseExact(id, "D", out var topicId)) { if (signal is not null) tx.Delete(key); continue; }
            var topic = await tx.GetAsync<CloudTopicRecord>(CloudRecords.TopicKey(topicId), token);
            var location = await tx.GetAsync<CloudLocationRecord>(CloudRecords.LocationKey(topicId), token);
            var work = await tx.GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(topicId), token);
            // Stopped work and pictures retained for text are not invitations to enqueue another attempt.
            var held = work?.Stage == ProcessingStage.AwaitingText ||
                location?.Folder == SystemFolder.RawInput && work?.Stage == ProcessingStage.Cancelled;
            if (topic is null || topic.FinalContent.Length != 0 || held || location?.Folder is not (SystemFolder.RawInput or SystemFolder.AiProcessing))
            { if (signal is not null) tx.Delete(key); continue; }
            var due = tx.UtcNowLowerBound;
            if (work?.RetryAtUtc is DateTime retry && retry > due) due = retry;
            if (work?.AttemptId is not null && work.LeaseUntilUtc is DateTime lease && lease > due) due = lease;
            if (due > tx.UtcNowLowerBound)
            {
                // The durable lease/retry is already authoritative. Avoid emitting an immediate Storage wake
                // for future work while repairing a lost signal; the next due reconciliation repairs it.
                if (signal is not null && signal.DueAtUtc < due) tx.Delete(key);
                continue;
            }
            if (signal is null || signal.DueAtUtc > tx.UtcNowLowerBound)
                CloudRecords.Signal(tx, "prepare", id, tx.UtcNowLowerBound);
        }
        if (ids.Length > 0 && ids[^1] != cursor?.LastKey) tx.Set(CursorKey, new Cursor(ids[^1]));
        return ids.Length;
    }, ct);

    public async Task RepairVectorIntentAsync(CancellationToken ct = default)
    {
        var snapshot = await workspace.ReadAsync(ct);
        var identity = await ContentIdentityAsync(snapshot, ct);
        var previous = await snapshot.GetAsync<CloudVectorProgress>(VectorProgressKey, ct);
        var configurationChanged = desiredVectors is not null
            && (await snapshot.GetAsync<DesiredVectors>(VectorConfigurationKey, ct) != desiredVectors || previous?.Enabled != desiredVectors.Enabled);
        if (previous?.ObservedContentIdentity == identity && !configurationChanged) return;
        await workspace.MutateAsync((tx, _) =>
        {
            // Never commit a pre-edit snapshot as the new desired vector representation.
            if (tx.Generation != snapshot.Generation) return Task.FromResult(false);
            var enabled = desiredVectors?.Enabled ?? previous?.Enabled;
            var hasMaterial = tx.Keys("topic:").Any() || tx.Keys("episode:").Any() || tx.Keys("vector:").Any();
            tx.Set(VectorProgressKey, new CloudVectorProgress(identity,
                enabled == false || !hasMaterial ? identity : configurationChanged ? null : previous?.CompletedContentIdentity, enabled, previous?.RepresentationIdentity));
            if (configurationChanged) tx.Set(VectorConfigurationKey, desiredVectors!);
            if (enabled != false && hasMaterial) CloudRecords.Signal(tx, "vector", "workspace", tx.UtcNowLowerBound);
            else tx.Delete(VectorSignalKey);
            return Task.FromResult(true);
        }, ct);
    }

    // Full current search material only; unrelated receipts, queue sends and diagnostic mutations do not dirty vectors.
    public static async Task<string> ContentIdentityAsync(WorkspaceSnapshot snapshot, CancellationToken ct = default)
    {
        var topics = await snapshot.ListAsync<CloudTopicRecord>("topic:", ct);
        var episodes = await snapshot.ListAsync<CloudEpisodeRecord>("episode:", ct);
        var locations = await snapshot.ListAsync<CloudLocationRecord>("location:", ct);
        var current = await CloudRecords.CurrentAsync(snapshot, ct);
        // A completed predecessor workspace needs a sweep even without an editorial edit.
        // Version the wake checkpoint, not the index generation: unchanged vectors stay valid.
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { VectorProjection = "written-original-v1", Topics = topics, Episodes = episodes, Locations = locations, Current = current })));
    }

    public async Task<bool> ScheduleAsync(bool includeFuture, CancellationToken ct = default)
    {
        var snapshot = await workspace.ReadAsync(ct);
        var signals = await snapshot.ListAsync<CloudWorkSignal>("signal:", ct);
        var earliest = signals.Select(s => (DateTime?)s.DueAtUtc).Min();
        if (earliest is null || !includeFuture && earliest > snapshot.UtcNowLowerBound) return false;
        var delay = earliest.Value > snapshot.UtcNowLowerBound ? earliest.Value - snapshot.UtcNowLowerBound : TimeSpan.Zero;
        // Storage has a seven-day transport TTL. Long waits remain durable and are rechecked by reconciliation.
        if (delay >= TimeSpan.FromDays(7)) return false;
        if (delay > TimeSpan.Zero)
        {
            var scheduled = await snapshot.GetAsync<ScheduledWake>("cloud-scheduled-wake", ct);
            if (scheduled?.DueAtUtc == earliest && scheduled.DueAtUtc > snapshot.UtcNowLowerBound) return false;
        }
        await new AzureWorkQueue(workspace).WakeAsync(delay, ct);
        if (delay > TimeSpan.Zero)
            await workspace.MutateAsync((tx, _) => { tx.Set("cloud-scheduled-wake", new ScheduledWake(earliest.Value)); return Task.FromResult(true); }, ct);
        return true;
    }

    private async Task PruneMalformedCompletionSignalsAsync(CancellationToken ct)
    {
        const string prefix = "signal:delivery:";
        var snapshot = await workspace.ReadAsync(ct);
        var keys = snapshot.Keys(prefix).Where(key => !Guid.TryParseExact(key[prefix.Length..], "D", out var id) ||
            key[prefix.Length..] != id.ToString("D")).Take(batchSize).ToArray();
        if (keys.Length == 0) return;
        await workspace.MutateAsync((tx, _) =>
        {
            foreach (var key in keys) tx.Delete(key);
            return Task.FromResult(true);
        }, ct);
    }
}
