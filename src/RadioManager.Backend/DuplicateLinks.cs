using System.Text.Json;
using MySqlConnector;
using RadioManager.Storage;

namespace RadioManager.Backend;

internal sealed class DuplicateTargetRequiredException() : InvalidOperationException("Choose the original Topic before filing a duplicate.");

// The current editorial association, separate from Topic fields and from replaceable AI stage caches.
// An empty record deliberately supersedes any legacy evidence for this filing.
internal sealed record DuplicateLinks(Guid TopicId, Guid? AttemptId, Guid[] TargetIds)
{
    internal const int MaximumTargets = 25; // Same bound as preparation's candidate search.
    internal const string Prefix = "duplicate-links:";
    internal static string Key(Guid id) => Prefix + id.ToString("D");
    internal bool IsValid => TopicId != Guid.Empty && AttemptId != Guid.Empty && TargetIds is { Length: <= MaximumTargets } &&
        TargetIds.All(id => id != Guid.Empty && id != TopicId) && TargetIds.Distinct().Count() == TargetIds.Length;
    internal static bool IsRelevant(SystemFolder? folder) => folder is SystemFolder.Review or SystemFolder.Duplicates;

    internal static Guid[] Normalize(Guid subject, IReadOnlyList<Guid>? targetIds)
        => targetIds is null ? [] : targetIds.Take(MaximumTargets).Where(id => id != Guid.Empty && id != subject).Distinct().ToArray();

    internal static void ValidateChoice(Guid subject, SystemFolder folder, Guid targetId)
    {
        if (!IsRelevant(folder)) throw new ArgumentOutOfRangeException(nameof(folder));
        if (targetId == Guid.Empty || targetId == subject) throw new ArgumentException("Choose a different Topic as the duplicate target.", nameof(targetId));
    }

    internal static bool CanAttribute(Topic topic, SystemFolder completionFolder, long? capturedRevision)
    {
        // A later manual move into Duplicates did not record which original the presenter meant.
        if (!IsRelevant(completionFolder) || topic.Location.Folder != completionFolder || topic.Revision < 3) return false;
        // Older MySQL completions without a Review context have no revision. The earliest
        // publication is revision 3 (create, enter Processing, publish). At 3 or 4 there
        // cannot have been two movements after that publication. Do not guess beyond this.
        var completionRevision = capturedRevision ?? 3;
        if (completionRevision < 3 || completionRevision > topic.Revision) return false;
        return topic.Revision - completionRevision <= 1;
    }

    internal static DuplicateLinks? FromHistoricalMatch(Topic topic, Guid attemptId, SystemFolder completionFolder, string? json)
    {
        if (attemptId == Guid.Empty || json is null) return null;
        SimilarityReview evidence;
        try { evidence = PreparationAgents.Parse<SimilarityReview>(json); }
        catch (InvalidPreparationException) { return null; }
        if (evidence.Matches is not { Length: > 0 and <= MaximumTargets }) return null;
        var seen = new HashSet<Guid>();
        var ids = new List<Guid>();
        foreach (var judgment in evidence.Matches)
        {
            if (judgment is null || !Guid.TryParse(judgment.TopicId, out var id) || id == Guid.Empty || id == topic.Id || !seen.Add(id) ||
                string.IsNullOrWhiteSpace(judgment.Reason) || judgment.Reason.Length > 2000 || judgment.Reason.Contains('\0') ||
                judgment.Relationship is not ("ClearRepeat" or "Uncertain" or "Unrelated" or "SubstantiveUpdate") ||
                judgment.Relationship == "ClearRepeat" && judgment.MeaningfulNewFacts ||
                judgment.Relationship == "SubstantiveUpdate" && !judgment.MeaningfulNewFacts ||
                completionFolder == SystemFolder.Duplicates && judgment.Relationship == "Uncertain") return null;
            if (judgment.Relationship is "ClearRepeat" or "Uncertain") ids.Add(id);
        }
        return new(topic.Id, attemptId, ids.ToArray());
    }

    internal static Guid[]? ParseIds(string value)
    {
        if (value.Length > 1024) return null;
        try { return JsonSerializer.Deserialize<Guid[]>(value); }
        catch (JsonException) { return null; }
    }
}

internal static class SqlDuplicateLinks
{
    internal static async Task<DuplicateLinks?> ReadAsync(MySqlConnection c, MySqlTransaction tx, Topic topic, CancellationToken ct)
    {
        if (!DuplicateLinks.IsRelevant(topic.Location.Folder)) return null;
        await using (var command = Command(c, tx, "SELECT AttemptId,TargetIds FROM TopicDuplicateLinks WHERE TopicId=@id", topic.Id))
        await using (var row = await command.ExecuteReaderAsync(ct))
            if (await row.ReadAsync(ct))
            {
                var ids = DuplicateLinks.ParseIds(row.GetString(1));
                if (ids is null) return null;
                var record = new DuplicateLinks(topic.Id, row.IsDBNull(0) ? null : row.GetGuid(0), ids);
                return record.IsValid ? record : null;
            }

        // The stage payload was written only after validating the exact original candidate set.
        // Its AttemptId is the writer, not the last cache reader. Refuse a reused payload
        // from another attempt rather than inferring a match from today's corpus or diagnostics.
        await using var legacy = Command(c, tx, """
            SELECT s.AttemptId,s.ResultJson,p.FinalFolder,p.SourceUniqueId,r.TopicRevision
            FROM PreparationStages s
            JOIN ProcessingCompletions p ON p.AttemptId=s.AttemptId AND p.TopicId=s.TopicId
            JOIN PreparationDiagnostics d ON d.TopicId=s.TopicId AND d.AttemptId=s.AttemptId AND d.Stage=s.Stage
            LEFT JOIN TelegramReviewContexts r ON r.AttemptId=s.AttemptId AND p.FinalFolder='Review'
            WHERE s.TopicId=@id AND s.Stage='Similarity' AND d.Code IN ('Validated','Reused','SemanticCheckIncomplete')
            """, topic.Id);
        await using var evidence = await legacy.ExecuteReaderAsync(ct);
        if (!await evidence.ReadAsync(ct) || !Enum.TryParse<SystemFolder>(evidence.GetString(2), out var folder) || folder.ToString() != evidence.GetString(2) ||
            (evidence.IsDBNull(3) ? null : evidence.GetString(3)) != topic.SourceUniqueId ||
            !DuplicateLinks.CanAttribute(topic, folder, evidence.IsDBNull(4) ? null : evidence.GetInt64(4))) return null;
        return DuplicateLinks.FromHistoricalMatch(topic, evidence.GetGuid(0), folder, evidence.GetString(1));
    }

    internal static async Task<Guid[]> ExistingAsync(MySqlConnection c, MySqlTransaction tx, Guid[] candidates, CancellationToken ct)
    {
        if (candidates.Length == 0) return [];
        // Match actual locations under the same writer transaction and protect them through commit.
        var parameters = candidates.Select((_, i) => "@t" + i).ToArray();
        await using var cmd = new MySqlCommand($"SELECT TopicId FROM TopicLocations WHERE TopicId IN ({string.Join(',', parameters)}) FOR SHARE", c, tx);
        for (var i = 0; i < candidates.Length; i++) cmd.Parameters.AddWithValue(parameters[i], candidates[i].ToString("D"));
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        var existing = new HashSet<Guid>();
        while (await rows.ReadAsync(ct)) existing.Add(rows.GetGuid(0));
        return candidates.Where(existing.Contains).ToArray();
    }

    internal static async Task WriteAsync(MySqlConnection c, MySqlTransaction tx, DuplicateLinks links, CancellationToken ct)
    {
        await using var cmd = Command(c, tx, """
            INSERT INTO TopicDuplicateLinks (TopicId,AttemptId,TargetIds) VALUES (@id,@attempt,@targets)
            ON DUPLICATE KEY UPDATE AttemptId=@attempt,TargetIds=@targets
            """, links.TopicId);
        cmd.Parameters.AddWithValue("attempt", (object?)links.AttemptId?.ToString("D") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("targets", JsonSerializer.Serialize(links.TargetIds));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    internal static async Task ClearAsync(MySqlConnection c, MySqlTransaction tx, Guid id, CancellationToken ct)
    {
        await using var cmd = Command(c, tx, "DELETE FROM TopicDuplicateLinks WHERE TopicId=@id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static MySqlCommand Command(MySqlConnection c, MySqlTransaction tx, string text, Guid id)
    {
        var command = new MySqlCommand(text, c, tx);
        command.Parameters.AddWithValue("id", id.ToString("D"));
        return command;
    }
}

internal static class CloudDuplicateLinks
{
    private sealed record StageEvidence(Guid AttemptId, string ResultJson);
    private sealed record DiagnosticEvidence(Guid AttemptId, PreparationStep Step, PreparationDiagnosticCode Code);

    internal static async Task<DuplicateLinks?> ReadAsync(WorkspaceSnapshot snapshot, Topic topic, CancellationToken ct)
    {
        try { return await ReadCoreAsync(snapshot, topic, ct); }
        catch (JsonException) { return null; } // A malformed saved link or evidence is repairable, not proof.
    }

    private static async Task<DuplicateLinks?> ReadCoreAsync(WorkspaceSnapshot snapshot, Topic topic, CancellationToken ct)
    {
        if (!DuplicateLinks.IsRelevant(topic.Location.Folder)) return null;
        var record = await snapshot.GetAsync<DuplicateLinks>(DuplicateLinks.Key(topic.Id), ct);
        if (record is not null) return record.TopicId == topic.Id && record.IsValid ? record : null;

        // Resolve exact keys only, never scan history or perform a new search under the HEAD lease.
        var stage = await snapshot.GetAsync<StageEvidence>($"preparation-stage:{topic.Id:D}:Similarity", ct);
        if (stage is null || stage.AttemptId == Guid.Empty) return null;
        var completion = await snapshot.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(stage.AttemptId), ct);
        if (completion is null || completion.AttemptId != stage.AttemptId || completion.TopicId != topic.Id || completion.SourceUniqueId != topic.SourceUniqueId) return null;
        // Earlier SQL imports wrote import-time revisions on completions without a captured context.
        // Those values must never be treated as proof of the revision at which the decision was made.
        var hasReviewContext = completion.FinalFolder == SystemFolder.Review && Guid.TryParseExact(completion.ReviewToken, "N", out _);
        long? captured = !hasReviewContext && snapshot.Keys("legacy-catalog").Contains("legacy-catalog", StringComparer.Ordinal) ? null : completion.TopicRevision;
        if (!DuplicateLinks.CanAttribute(topic, completion.FinalFolder, captured)) return null;
        var diagnostic = await snapshot.GetAsync<DiagnosticEvidence>($"preparation-diagnostic:{topic.Id:D}:{stage.AttemptId:D}:Similarity", ct);
        if (diagnostic is not { Step: PreparationStep.Similarity, Code: PreparationDiagnosticCode.Validated or PreparationDiagnosticCode.Reused or PreparationDiagnosticCode.SemanticCheckIncomplete }
            || diagnostic.AttemptId != stage.AttemptId) return null;
        return DuplicateLinks.FromHistoricalMatch(topic, stage.AttemptId, completion.FinalFolder, stage.ResultJson);
    }

    internal static async Task<Guid[]> ExistingAsync(WorkspaceSnapshot snapshot, Guid[] candidates, CancellationToken ct)
    {
        var existing = new bool[candidates.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Length), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (i, token) => existing[i] = await CloudRecords.TopicAsync(snapshot, candidates[i], token) is { } topic && topic.Id == candidates[i]);
        return candidates.Where((_, i) => existing[i]).ToArray();
    }

    internal static void Write(WorkspaceTransaction tx, DuplicateLinks links) => tx.Set(DuplicateLinks.Key(links.TopicId), links);
    internal static void Clear(WorkspaceTransaction tx, Guid id) => tx.Delete(DuplicateLinks.Key(id));
}