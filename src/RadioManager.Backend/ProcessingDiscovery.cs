using System.Data;
namespace RadioManager.Backend;

public sealed partial class ProcessingService
{
    // Advisory only: short transaction advances a durable circular UUID cursor, never grants ownership.
    // Cursor rotation also covers claim races and a continuous stream of lower UUID arrivals.
    public async Task<IReadOnlyList<Guid>> DiscoverEligibleAsync(int limit, CancellationToken ct = default)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var c = await Connect(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var cursor = Command(c, tx, "SELECT LastTopicId FROM PreparationDiscoveryCursor WHERE Id=1 FOR UPDATE");
        var last = (string)(await cursor.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("Runner schema is missing."));
        var ids = new List<Guid>();
        await using (var cmd = Command(c, tx, """
            SELECT t.Id FROM Topics t JOIN TopicLocations l ON l.TopicId=t.Id
            LEFT JOIN ProcessingWork w ON w.TopicId=t.Id
            WHERE l.Folder IN ('Raw Input','AI Processing') AND OCTET_LENGTH(t.FinalContent)=0
              AND (w.Stage IS NULL OR w.Stage<>'AwaitingText')
              AND (w.AttemptId IS NULL OR w.LeaseUntil<=UTC_TIMESTAMP(6))
              AND (w.RetryAt IS NULL OR w.RetryAt<=UTC_TIMESTAMP(6))
            ORDER BY (t.Id>@last) DESC,t.Id LIMIT @limit
            """, ("last", last), ("limit", limit)))
        {
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) ids.Add(r.GetGuid(0));
        }
        if (ids.Count > 0) await Execute(c, tx, "UPDATE PreparationDiscoveryCursor SET LastTopicId=@last WHERE Id=1", ct, ("last", ids[^1].ToString()));
        await tx.CommitAsync(ct);
        return ids;
    }
}
