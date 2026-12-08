using System.Data;
using System.Text.Json;
using MySqlConnector;

namespace RadioManager.Backend;

public sealed record VectorIndexStatus(string? Collection, string? Representation, bool WriterConnected, bool RebuildRequested,
    DateTime? LastCompletedUtc, DateTime? LastBatchUtc, string? LastFailure, long IncompleteMaterials, long IndexedMaterials);

// A maintenance session owns its collection exclusively. Loss of the MySQL session NEVER resumes
// that collection: a fresh owner builds a fresh namespace, isolating late remote writes after lock loss.
public sealed class VectorIndexMaintenance : IAsyncDisposable
{
    private readonly string connectionString;
    private readonly VectorOptions options;
    private readonly IVectorEmbedding embeddings;
    private readonly QdrantVectorStore vectors;
    private readonly SemaphoreSlim gate = new(1);
    private MySqlConnection? connection;
    private string? owner;
    private string? collection;
    private bool uncertainWrite;
    private async Task Write(Func<Task> operation)
    {
        uncertainWrite = true;
        await operation();
        uncertainWrite = false;
    }
    private string LockName => "rm-vector-" + VectorOptions.Hash(new MySqlConnectionStringBuilder(connectionString).Database + ":" + options.IndexName)[..40];
    public VectorIndexMaintenance(string connectionString, VectorOptions options, IVectorEmbedding embeddings, QdrantVectorStore vectors)
    { options.Validate(); this.connectionString = connectionString; this.options = options; this.embeddings = embeddings; this.vectors = vectors; }

    private async Task<MySqlCommand> Command(string sql, CancellationToken ct, params (string, object?)[] values)
    {
        if (connection is null || connection.State != ConnectionState.Open) throw new InvalidOperationException("Vector writer session lost.");
        await using var check = new MySqlCommand("SELECT IS_USED_LOCK(@lock)=CONNECTION_ID()", connection) { CommandTimeout = 10 };
        check.Parameters.AddWithValue("lock", LockName);
        if (Convert.ToInt32(await check.ExecuteScalarAsync(ct)) != 1) throw new InvalidOperationException("Vector writer fenced.");
        var command = new MySqlCommand(sql, connection) { CommandTimeout = 10 };
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        command.Parameters.AddWithValue("index", options.IndexName);
        return command;
    }
    private async Task Execute(string sql, CancellationToken ct, params (string, object?)[] values)
    { await using var command = await Command(sql, ct, values); await command.ExecuteNonQueryAsync(ct); }
    private async Task<object?> Scalar(string sql, CancellationToken ct, params (string, object?)[] values)
    { await using var command = await Command(sql, ct, values); var v = await command.ExecuteScalarAsync(ct); return v is DBNull ? null : v; }

    public static async Task RequestRebuildAsync(string connectionString, string indexName, CancellationToken ct = default)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(indexName, "^rmv_[a-z0-9_]{1,32}$")) throw new ArgumentException("Invalid vector namespace.");
        await using var sql = new MySqlConnection(connectionString); await sql.OpenAsync(ct);
        await using var command = new MySqlCommand("INSERT INTO VectorIndexes (IndexName,RebuildRequested) VALUES (@index,TRUE) ON DUPLICATE KEY UPDATE RebuildRequested=TRUE,LastCompletedUtc=NULL", sql);
        command.Parameters.AddWithValue("index", indexName); await command.ExecuteNonQueryAsync(ct);
    }
    public async Task<VectorIndexStatus?> GetStatusAsync(CancellationToken ct = default)
    {
        await using var sql = new MySqlConnection(connectionString); await sql.OpenAsync(ct);
        await using var command = new MySqlCommand("SELECT CollectionName,Representation,IS_USED_LOCK(@lock) IS NOT NULL,RebuildRequested,LastCompletedUtc,LastBatchUtc,LastFailure,(SELECT COUNT(*) FROM VectorMaterials WHERE IndexName=@index AND ContentHash IS NULL),(SELECT COUNT(*) FROM VectorMaterials WHERE IndexName=@index AND ContentHash IS NOT NULL) FROM VectorIndexes WHERE IndexName=@index", sql);
        command.Parameters.AddWithValue("lock", LockName); command.Parameters.AddWithValue("index", options.IndexName);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        DateTime? Time(int i) => reader.IsDBNull(i) ? null : DateTime.SpecifyKind(reader.GetDateTime(i), DateTimeKind.Utc);
        return new(Text(0), Text(1), reader.GetBoolean(2), reader.GetBoolean(3), Time(4), Time(5), Text(6), reader.GetInt64(7), reader.GetInt64(8));
    }
    private async Task<bool> Open(CancellationToken ct)
    {
        if (connection is not null && connection.State == ConnectionState.Open) return true;
        await Close();
        connection = new MySqlConnection(connectionString); await connection.OpenAsync(ct);
        await using var acquire = new MySqlCommand("SELECT GET_LOCK(@lock,0)", connection);
        acquire.Parameters.AddWithValue("lock", LockName);
        if (Convert.ToInt32(await acquire.ExecuteScalarAsync(ct)) != 1) { await Close(); return false; }
        await Execute("INSERT IGNORE INTO VectorIndexes (IndexName) VALUES (@index)", ct);
        var previousOwner = await Scalar("SELECT Owner FROM VectorIndexes WHERE IndexName=@index", ct) as string;
        var representation = await Scalar("SELECT Representation FROM VectorIndexes WHERE IndexName=@index", ct) as string;
        collection = await Scalar("SELECT CollectionName FROM VectorIndexes WHERE IndexName=@index", ct) as string;
        if (previousOwner is null && representation == VectorMaterial.GenerationRepresentation(options) && collection is not null)
        {
            // Only a clean checkpoint releases ownership. An abandoned or failed session forces
            // a fresh generation, so late writes from that session cannot enter a resumed collection.
            owner = Guid.NewGuid().ToString("N");
            await Execute("UPDATE VectorIndexes SET Owner=@owner WHERE IndexName=@index", ct, ("owner", owner));
        }
        else await NewGeneration(ct);
        return true;
    }
    private async Task NewGeneration(CancellationToken ct)
    {
        owner = Guid.NewGuid().ToString("N"); collection = options.IndexName + "_" + owner;
        // Write intent before creation so an interrupted create can be collected safely later.
        await Execute("INSERT INTO VectorCollections VALUES (@index,@collection)", ct, ("collection", collection));
        await Execute("UPDATE VectorIndexes SET Owner=@owner,CollectionName=@collection,Representation=@identity,CursorKey='',PassEndKey=NULL,PassNumber=1,Failures=0,RebuildRequested=FALSE,LastCompletedUtc=NULL,LastFailure=NULL WHERE IndexName=@index", ct,
            ("owner", owner), ("collection", collection), ("identity", VectorMaterial.GenerationRepresentation(options)));
        await Execute("DELETE FROM VectorMaterials WHERE IndexName=@index", ct);
        await embeddings.ValidateIdentityAsync(ct);
        await Write(() => vectors.CreateAsync(collection, options.Dimensions, ct));
    }
    public async Task<bool> RunBatchAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        try
        {
            if (!await Open(token)) return false;
            // Fail closed after lock loss; never resurrect the old collection on a new session.
            if (await Scalar("SELECT Owner FROM VectorIndexes WHERE IndexName=@index", token) as string != owner) throw new InvalidOperationException("Vector owner changed.");
            if (Convert.ToBoolean(await Scalar("SELECT RebuildRequested FROM VectorIndexes WHERE IndexName=@index", token)) ||
                !await vectors.ExistsAsync(collection!, options.Dimensions, token)) await NewGeneration(token);
            await embeddings.ValidateIdentityAsync(token);
            await CleanupGeneration(token);
            var pass = Convert.ToInt64(await Scalar("SELECT PassNumber FROM VectorIndexes WHERE IndexName=@index", token));
            var cursor = (string)(await Scalar("SELECT CursorKey FROM VectorIndexes WHERE IndexName=@index", token))!;
            var endKey = await Scalar("SELECT PassEndKey FROM VectorIndexes WHERE IndexName=@index", token) as string;
            if (endKey is null)
            {
                endKey = await Scalar("SELECT MAX(MaterialKey) FROM (SELECT CONCAT('t:',Id) MaterialKey FROM Topics UNION ALL SELECT CONCAT('e:',Id) MaterialKey FROM Episodes) m", token) as string ?? "";
                await Execute("UPDATE VectorIndexes SET PassEndKey=@end WHERE IndexName=@index", token, ("end", endKey));
            }
            var keys = new List<string>();
            await using (var query = await Command("SELECT MaterialKey FROM (SELECT CONCAT('t:',Id) MaterialKey FROM Topics UNION ALL SELECT CONCAT('e:',Id) MaterialKey FROM Episodes) m WHERE MaterialKey>@cursor AND MaterialKey<=@end ORDER BY MaterialKey LIMIT @limit", token, ("cursor", cursor), ("end", endKey), ("limit", options.BatchSize)))
            await using (var reader = await query.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token)) keys.Add(reader.GetString(0));
            foreach (var key in keys)
            {
                using var materialDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                materialDeadline.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, 120 / options.BatchSize)));
                try { await Reconcile(key, pass, materialDeadline.Token); }
                catch (Exception error) when (!uncertainWrite && (!token.IsCancellationRequested || error is not OperationCanceledException) && connection?.State == ConnectionState.Open)
                {
                    // One bad record must not starve later keys. No exception messages/source text persist.
                    var code = error switch
                    {
                        VectorMaterialLimitException => "MaterialTooLarge",
                        OperationCanceledException => "MaterialDeadline",
                        InvalidDataException => "InvalidEmbeddingData",
                        HttpRequestException => "EmbeddingUnavailable",
                        _ => "MaterialFailed"
                    };
                    await Execute("INSERT INTO VectorMaterials (IndexName,MaterialKey,SeenPass,Failure) VALUES (@index,@key,@pass,@failure) ON DUPLICATE KEY UPDATE ContentHash=NULL,SeenPass=@pass,Failure=@failure", token, ("key", key), ("pass", pass), ("failure", code));
                    await Execute("UPDATE VectorIndexes SET Failures=Failures+1,LastCompletedUtc=NULL,LastFailure=@failure WHERE IndexName=@index", token, ("failure", code));
                    if (error is VectorMaterialLimitException)
                    {
                        await Execute("UPDATE VectorMaterials SET PendingHash=NULL,NextChunk=0,IndexedUtc=NULL WHERE IndexName=@index AND MaterialKey=@key", token, ("key", key));
                        await Write(() => vectors.DeleteMaterialAsync(collection!, key, token));
                    }
                }
                await Execute("UPDATE VectorIndexes SET CursorKey=@cursor WHERE IndexName=@index", token, ("cursor", key));
            }
            if (keys.Count == 0)
            {
                // Cleanup itself is keyset/batch bounded; finish sweep only once every old manifest is visited.
                var obsolete = new List<string>();
                await using (var query = await Command("SELECT MaterialKey FROM VectorMaterials WHERE IndexName=@index AND SeenPass<@pass ORDER BY MaterialKey LIMIT @limit", token, ("pass", pass), ("limit", options.BatchSize)))
                await using (var reader = await query.ExecuteReaderAsync(token))
                    while (await reader.ReadAsync(token)) obsolete.Add(reader.GetString(0));
                foreach (var key in obsolete)
                {
                    if (await Material(key, token) is not null)
                        await Execute("UPDATE VectorMaterials SET SeenPass=@pass WHERE IndexName=@index AND MaterialKey=@key", token, ("pass", pass), ("key", key));
                    else
                    {
                        await Write(() => vectors.DeleteMaterialAsync(collection!, key, token));
                        await Execute("DELETE FROM VectorMaterials WHERE IndexName=@index AND MaterialKey=@key", token, ("key", key));
                    }
                }
                if (obsolete.Count == 0)
                    await Execute("UPDATE VectorIndexes SET LastCompletedUtc=IF(Failures=0 AND RebuildRequested=FALSE,UTC_TIMESTAMP(6),NULL),LastFailure=IF(Failures=0,NULL,LastFailure),CursorKey='',PassEndKey=NULL,PassNumber=PassNumber+1,Failures=0 WHERE IndexName=@index", token);
            }
            // Park only after every request has completed successfully (or embedding-only failure
            // has been recorded). Other Quartz nodes can resume this exact committed checkpoint.
            await Execute("UPDATE VectorIndexes SET LastBatchUtc=UTC_TIMESTAMP(6),Owner=NULL WHERE IndexName=@index", token);
            await Close();
            return true;
        }
        catch
        {
            try
            {
                using var diagnostic = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await Execute("UPDATE VectorIndexes SET LastCompletedUtc=NULL,LastFailure='BatchFailed' WHERE IndexName=@index AND Owner=@owner", diagnostic.Token, ("owner", owner));
            }
            catch { /* Database outage: disconnected writer is visible through IS_USED_LOCK. */ }
            await Close();
            throw;
        }
        finally { gate.Release(); }
    }
    private async Task<VectorMaterialSnapshot?> Material(string key, CancellationToken ct, MySqlTransaction? transaction = null)
    {
        if (transaction is null) _ = await Scalar("SELECT Owner FROM VectorIndexes WHERE IndexName=@index", ct);
        return await VectorMaterial.ReadAsync(connection!, transaction, key, options, ct, transaction is not null);
    }
    private async Task Reconcile(string key, long pass, CancellationToken ct)
    {
        var material = await Material(key, ct);
        if (material is null) return;
        var hash = material.Hash;
        var previous = await Scalar("SELECT ContentHash FROM VectorMaterials WHERE IndexName=@index AND MaterialKey=@key", ct, ("key", key)) as string;
        if (previous == hash)
        {
            await Execute("UPDATE VectorMaterials SET SeenPass=@pass WHERE IndexName=@index AND MaterialKey=@key", ct, ("key", key), ("pass", pass));
            return;
        }
        await Execute("INSERT INTO VectorMaterials (IndexName,MaterialKey,SeenPass) VALUES (@index,@key,@pass) ON DUPLICATE KEY UPDATE ContentHash=NULL,IndexedUtc=NULL,SeenPass=@pass,Failure='Updating'", ct, ("key", key), ("pass", pass));
        await Execute("UPDATE VectorIndexes SET LastCompletedUtc=NULL WHERE IndexName=@index", ct);
        var pendingHash = await Scalar("SELECT PendingHash FROM VectorMaterials WHERE IndexName=@index AND MaterialKey=@key", ct, ("key", key)) as string;
        if (pendingHash != hash)
        {
            // Invalidate before deletion; retrying an interrupted delete is safe.
            await Execute("UPDATE VectorMaterials SET PendingHash=NULL,NextChunk=0 WHERE IndexName=@index AND MaterialKey=@key", ct, ("key", key));
            await Write(() => vectors.DeleteMaterialAsync(collection!, key, ct));
            await Execute("UPDATE VectorMaterials SET PendingHash=@hash WHERE IndexName=@index AND MaterialKey=@key", ct, ("hash", hash), ("key", key));
        }
        var number = Convert.ToInt32(await Scalar("SELECT NextChunk FROM VectorMaterials WHERE IndexName=@index AND MaterialKey=@key", ct, ("key", key)));
        var chunks = options.Chunks(material.Text).ToArray();
        var stopAt = Math.Min(number + 4, chunks.Length);
        for (; number < stopAt; number++)
        {
            var chunk = chunks[number];
            var vector = await embeddings.EmbedDocumentAsync(chunk, ct);
            VectorHttp.ValidateVector(vector, options.Dimensions);
            // Lock/session check before each remote write and before metadata publication.
            _ = await Scalar("SELECT Owner FROM VectorIndexes WHERE IndexName=@index", ct);
            var pointHash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(collection + ":" + key + ":" + hash + ":" + number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            await Write(() => vectors.PutAsync(collection!, new Guid(pointHash.AsSpan(0, 16)), key, hash, options.Identity, number, vector, ct));
            await Execute("UPDATE VectorMaterials SET NextChunk=@next WHERE IndexName=@index AND MaterialKey=@key", ct, ("next", number + 1), ("key", key));
        }
        if (number < chunks.Length)
        {
            await Execute("UPDATE VectorIndexes SET Failures=Failures+1 WHERE IndexName=@index", ct);
            return; // Fair next sweep resumes bounded chunk work, rather than starving later material.
        }
        await using var transaction = await connection!.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        // Hold the authoritative row through publication, closing the edit-between-check-and-save race.
        if (key.StartsWith("e:", StringComparison.Ordinal))
        {
            await using var currentLock = new MySqlCommand("SELECT Singleton FROM CurrentEpisode WHERE Singleton=1 FOR SHARE", connection, transaction);
            await currentLock.ExecuteScalarAsync(ct);
        }
        var latest = await Material(key, ct, transaction);
        if (latest is null || latest.Hash != hash)
        {
            await transaction.RollbackAsync(ct);
            await Write(() => vectors.DeleteMaterialAsync(collection!, key, ct));
            await Execute("UPDATE VectorMaterials SET PendingHash=NULL,NextChunk=0,Failure='ChangedDuringIndexing' WHERE IndexName=@index AND MaterialKey=@key", ct, ("key", key));
            await Execute("UPDATE VectorIndexes SET Failures=Failures+1,LastFailure='ChangedDuringIndexing' WHERE IndexName=@index", ct);
            return;
        }
        await using var publish = new MySqlCommand("UPDATE VectorMaterials SET ContentHash=@hash,ChunkCount=@count,IndexedUtc=UTC_TIMESTAMP(6),Failure=NULL WHERE IndexName=@index AND MaterialKey=@key", connection, transaction);
        publish.Parameters.AddWithValue("hash", hash); publish.Parameters.AddWithValue("count", number);
        publish.Parameters.AddWithValue("index", options.IndexName); publish.Parameters.AddWithValue("key", key);
        await publish.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }
    private async Task CleanupGeneration(CancellationToken ct)
    {
        var old = await Scalar("SELECT CollectionName FROM VectorCollections WHERE IndexName=@index AND CollectionName<>@collection ORDER BY CollectionName LIMIT 1", ct, ("collection", collection)) as string;
        if (old is null) return;
        await Write(() => vectors.DeleteCollectionAsync(old, ct));
        await Execute("DELETE FROM VectorCollections WHERE IndexName=@index AND CollectionName=@collection", ct, ("collection", old));
    }
    private async Task Close()
    {
        if (connection is not null)
        {
            // MySQL named locks are session-scoped and survive returning a pooled connection. Release explicitly,
            // and clear the pool on failure so a still-live pooled session cannot retain ownership indefinitely.
            try
            {
                if (connection.State == ConnectionState.Open)
                {
                    await using var release = new MySqlCommand("SELECT RELEASE_LOCK(@lock)", connection) { CommandTimeout = 3 };
                    release.Parameters.AddWithValue("lock", LockName); await release.ExecuteScalarAsync();
                }
            }
            catch { MySqlConnection.ClearPool(connection); }
            await connection.DisposeAsync(); connection = null;
        }
        owner = null; collection = null; uncertainWrite = false;
    }
    public async ValueTask DisposeAsync()
    { await gate.WaitAsync(); try { await Close(); } finally { gate.Release(); } }
}
