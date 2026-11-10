using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;

namespace RadioManager.Telegram;

// MySQL staging keeps bounded physical bytes outside Topics and the editorial attachment namespace.
// All per-source methods are called under TelegramRouting's source lock. No provider work in a transaction.
internal sealed class TelegramMedia(TelegramSettings settings, SubmissionMedia? understanding,
    Func<JsonElement, CancellationToken, Task<List<IncomingAttachment>>> download)
{
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal async Task Cleanup(CancellationToken ct)
    {
        // Bounded batches; source metadata/interpretations are retained, original staging bytes expire.
        await using var c = new MySqlConnection(settings.MySql); await c.OpenAsync(ct);
        await using var command = new MySqlCommand("UPDATE TelegramRoutingMedia SET Originals=NULL, WorkState='Expired' WHERE CreatedAt<TIMESTAMPADD(HOUR,-24,UTC_TIMESTAMP(6)) AND Originals IS NOT NULL LIMIT 20", c);
        await command.ExecuteNonQueryAsync(ct);
    }
    internal async Task<string?> Meaning(JsonElement update, CancellationToken ct)
    {
        var message = update.GetProperty("message");
        if (!message.TryGetProperty("photo", out _) && !message.TryGetProperty("voice", out _)) return "[]";
        var (state, originals, meaning, identity, hash) = await Read(update, ct);
        var sourceHash = Hash(update.GetRawText());
        if (hash is not null && hash != sourceHash) throw new TelegramFailure("media-source-rejected");
        if (state == "Expired") return null;
        // Cleanup also runs in the host loop; replay never renews the 24-hour staging lease.
        if (state is not null)
        {
            await using var expiryConnection = new MySqlConnection(settings.MySql); await expiryConnection.OpenAsync(ct);
            await using var expiry = Command(expiryConnection, update, "SELECT CreatedAt<TIMESTAMPADD(HOUR,-24,UTC_TIMESTAMP(6)) FROM TelegramRoutingMedia WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id");
            if (Convert.ToBoolean(await expiry.ExecuteScalarAsync(ct))) { await Release(update, ct); return null; }
        }
        if (state is null)
        {
            List<IncomingAttachment>? files = null;
            var staging = false;
            try
            {
                files = await download(message, ct);
                var retained = new List<SubmissionOriginal>();
                foreach (var file in files)
                {
                    using var buffer = new MemoryStream(); await file.Content.CopyToAsync(buffer, ct);
                    var bytes = buffer.ToArray();
                    if (bytes.Length > TelegramApi.FileLimit || retained.Sum(i => i.Bytes.Length) + bytes.Length > 12 * 1024 * 1024) throw new TelegramFailure("media-size-rejected");
                    retained.Add(new(new(Guid.NewGuid(), file.FileName, file.MediaType, file.Kind, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))), bytes));
                }
                originals = JsonSerializer.SerializeToUtf8Bytes(retained);
                staging = true;
                await Stage(update, sourceHash, originals, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch when (!staging) { return null; }
            finally { if (files is not null) foreach (var file in files) await file.Content.DisposeAsync(); }
        }
        if (understanding is null) return null;
        if (state == "Complete")
        {
            if (identity != understanding.Identity || originals is null || meaning is null) return null;
            try { understanding.ValidateRetained(Parse(originals), meaning); return meaning; }
            catch { return null; }
        }
        // Started means the previous process may have completed remote work. Do not silently rerun it.
        if (state is "Started" or "Failed") return null;
        await Execute(update, "UPDATE TelegramRoutingMedia SET WorkState='Started',CapabilityIdentity=@identity WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id", ct, ("identity", understanding.Identity));
        try
        {
            var sources = Parse(originals!);
            var meanings = new List<string>();
            foreach (var source in sources)
            {
                meanings.Add(await understanding.Interpret(source, ct));
                // Preserve each completed provider result even if a later independent attachment fails.
                await Execute(update, "UPDATE TelegramRoutingMedia SET Interpretation=@meaning WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id", ct, ("meaning", JsonSerializer.Serialize(meanings)));
            }
            meaning = JsonSerializer.Serialize(meanings);
            await Execute(update, "UPDATE TelegramRoutingMedia SET WorkState='Complete' WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id", ct);
            return meaning;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            await Execute(update, "UPDATE TelegramRoutingMedia SET WorkState='Failed' WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id", ct);
            return null;
        }
    }
    private async Task Stage(JsonElement update, string sourceHash, byte[] originals, CancellationToken ct)
    {
        await using var c = new MySqlConnection(settings.MySql); await c.OpenAsync(ct);
        var name = "rm-media-capacity-" + Hash(c.Database)[..40];
        await using var gate = new MySqlCommand("SELECT GET_LOCK(@name,5)", c); gate.Parameters.AddWithValue("name", name);
        if (Convert.ToInt32(await gate.ExecuteScalarAsync(ct)) != 1) throw new TelegramFailure("media-staging-busy");
        try
        {
            await using var capacity = new MySqlCommand("SELECT COUNT(*),COALESCE(SUM(OCTET_LENGTH(Originals)),0) FROM TelegramRoutingMedia WHERE Originals IS NOT NULL", c);
            await using (var r = await capacity.ExecuteReaderAsync(ct))
            {
                await r.ReadAsync(ct);
                if (r.GetInt64(0) >= 32 || r.GetDecimal(1) + originals.Length > 128 * 1024 * 1024) throw new TelegramFailure("media-staging-full", 60);
            }
            await using var save = Command(c, update, "INSERT INTO TelegramRoutingMedia (BotId,ChatId,MessageId,SourceHash,Originals) VALUES (@bot,@chat,@id,@hash,@originals)", ("hash", sourceHash), ("originals", originals));
            await save.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            await using var release = new MySqlCommand("SELECT RELEASE_LOCK(@name)", c); release.Parameters.AddWithValue("name", name);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); await release.ExecuteScalarAsync(deadline.Token);
        }
    }
    internal async Task<List<IncomingAttachment>?> Originals(JsonElement update, CancellationToken ct)
    {
        var row = await Read(update, ct);
        if (row.Hash is null) return null; // Explicit /add_news never stages.
        if (row.Hash != Hash(update.GetRawText()) || row.Bytes is null) throw new TelegramFailure("media-original-unavailable", permanent: true);
        return Parse(row.Bytes).Select(s => new IncomingAttachment(s.Info.FileName, s.Info.MediaType, s.Info.Kind, new MemoryStream(s.Bytes, false))).ToList();
    }
    private static SubmissionOriginal[] Parse(byte[] bytes)
    {
        var sources = JsonSerializer.Deserialize<SubmissionOriginal[]>(bytes) ?? throw new TelegramFailure("media-original-rejected");
        if (sources.Length is < 1 or > 2 || sources.Sum(s => (long)s.Bytes.Length) > 12 * 1024 * 1024 || sources.Any(s => s.Info.ByteLength != s.Bytes.Length || s.Info.Sha256 != Convert.ToHexString(SHA256.HashData(s.Bytes)))) throw new TelegramFailure("media-original-rejected");
        return sources;
    }
    internal Task Release(JsonElement update, CancellationToken ct) => Execute(update, "UPDATE TelegramRoutingMedia SET Originals=NULL WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id", ct);
    private async Task<(string? State, byte[]? Bytes, string? Meaning, string? Identity, string? Hash)> Read(JsonElement update, CancellationToken ct)
    {
        await using var c = new MySqlConnection(settings.MySql); await c.OpenAsync(ct);
        await using var command = Command(c, update, "SELECT WorkState,Originals,Interpretation,CapabilityIdentity,SourceHash FROM TelegramRoutingMedia WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id");
        await using var r = await command.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetString(0), r.IsDBNull(1) ? null : (byte[])r[1], r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4)) : (null, null, null, null, null);
    }
    private MySqlCommand Command(MySqlConnection c, JsonElement update, string sql, params (string, object?)[] values)
    {
        var message = update.GetProperty("message"); var command = new MySqlCommand(sql, c);
        command.Parameters.AddWithValue("bot", settings.BotId); command.Parameters.AddWithValue("chat", message.GetProperty("chat").GetProperty("id").GetInt64()); command.Parameters.AddWithValue("id", message.GetProperty("message_id").GetInt64());
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }
    private async Task Execute(JsonElement update, string sql, CancellationToken ct, params (string, object?)[] values)
    {
        await using var c = new MySqlConnection(settings.MySql); await c.OpenAsync(ct); await using var command = Command(c, update, sql, values); await command.ExecuteNonQueryAsync(ct);
    }
}
