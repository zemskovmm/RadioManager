using System.Text.Json;
using MySqlConnector;

namespace RadioManager.Telegram;

internal sealed class TelegramInbox : IAsyncDisposable
{
    private readonly MySqlConnection connection;
    private readonly long bot;
    private string LockName => "radiomanager-telegram-" + bot;
    public TelegramInbox(string mysql, long bot) { connection = new(mysql); this.bot = bot; }
    public async Task Open(CancellationToken stop)
    {
        await connection.OpenAsync(stop);
        await using var command = Command("SELECT GET_LOCK(@name,0)", ("name", LockName));
        if (Convert.ToInt32(await command.ExecuteScalarAsync(stop)) != 1) throw new TelegramFailure("poller-already-active");
        await using var insert = Command("INSERT IGNORE INTO TelegramPollState (BotId) VALUES (@bot)");
        await insert.ExecuteNonQueryAsync(stop);
    }
    public async Task<long> OwnerId(CancellationToken stop)
    {
        await Owned(stop);
        await using var command = Command("SELECT CONNECTION_ID()");
        return Convert.ToInt64(await command.ExecuteScalarAsync(stop));
    }
    private async Task Owned(CancellationToken stop)
    {
        await using var command = Command("SELECT IS_USED_LOCK(@name)=CONNECTION_ID()", ("name", LockName));
        if (Convert.ToInt32(await command.ExecuteScalarAsync(stop)) != 1) throw new TelegramFailure("poller-ownership-lost");
    }
    public async Task<long> Offset(CancellationToken stop)
    {
        await Owned(stop);
        await using var command = Command("SELECT NextOffset FROM TelegramPollState WHERE BotId=@bot");
        return Convert.ToInt64(await command.ExecuteScalarAsync(stop));
    }
    public async Task Persist(JsonElement batch, CancellationToken stop)
    {
        if (batch.ValueKind != JsonValueKind.Array || batch.GetArrayLength() > 20) throw new TelegramFailure("poll-batch-rejected");
        var entries = batch.EnumerateArray().Select(item => (Id: item.GetProperty("update_id").GetInt64(), Json: item.GetRawText())).ToArray();
        if (entries.Any(e => e.Id < 0 || e.Id == long.MaxValue) || entries.Select(e => e.Id).Distinct().Count() != entries.Length) throw new TelegramFailure("poll-batch-rejected");
        await Owned(stop);
        await using var transaction = await connection.BeginTransactionAsync(stop);
        foreach (var entry in entries)
        {
            await using var insert = Command("INSERT IGNORE INTO TelegramUpdates (BotId,UpdateId,Payload) VALUES (@bot,@id,@json)", ("id", entry.Id), ("json", entry.Json));
            insert.Transaction = transaction; await insert.ExecuteNonQueryAsync(stop);
        }
        if (entries.Length > 0)
        {
            await using var update = Command("UPDATE TelegramPollState SET NextOffset=GREATEST(NextOffset,@offset) WHERE BotId=@bot", ("offset", entries.Max(e => e.Id) + 1));
            update.Transaction = transaction; await update.ExecuteNonQueryAsync(stop);
        }
        await transaction.CommitAsync(stop);
    }
    public async Task<IReadOnlyList<(long Id, string Json)>> Pending(CancellationToken stop)
    {
        await Owned(stop);
        await using var command = Command("SELECT UpdateId,Payload FROM TelegramUpdates WHERE BotId=@bot AND Outcome IS NULL AND (RetryAt IS NULL OR RetryAt<=UTC_TIMESTAMP(6)) ORDER BY CASE WHEN JSON_CONTAINS_PATH(Payload,'one','$.callback_query') OR LEFT(COALESCE(JSON_UNQUOTE(JSON_EXTRACT(Payload,'$.message.text')),JSON_UNQUOTE(JSON_EXTRACT(Payload,'$.message.caption')),''),9)='/add_news' THEN 0 ELSE 1 END,UpdateId LIMIT 20");
        var items = new List<(long, string)>();
        await using var reader = await command.ExecuteReaderAsync(stop);
        while (await reader.ReadAsync(stop)) items.Add((reader.GetInt64(0), reader.GetString(1)));
        return items;
    }
    public async Task Finish(long id, string outcome, string? user, Guid? topic, CancellationToken stop)
    {
        await Owned(stop);
        await using var command = Command("UPDATE TelegramUpdates SET Outcome=@outcome,InternalUser=@user,TopicId=@topic WHERE BotId=@bot AND UpdateId=@id AND Outcome IS NULL", ("id", id), ("outcome", outcome), ("user", user), ("topic", topic?.ToString()));
        await command.ExecuteNonQueryAsync(stop);
    }
    public async Task Retry(long id, int seconds, CancellationToken stop)
    {
        await Owned(stop);
        await using var command = Command("UPDATE TelegramUpdates SET Attempts=LEAST(Attempts+1,1000000),RetryAt=TIMESTAMPADD(SECOND,GREATEST(@seconds,LEAST(300,5*POW(2,LEAST(Attempts,6)))) ,UTC_TIMESTAMP(6)) WHERE BotId=@bot AND UpdateId=@id AND Outcome IS NULL", ("seconds", seconds), ("id", id));
        await command.ExecuteNonQueryAsync(stop);
    }
    private MySqlCommand Command(string sql, params (string Name, object? Value)[] values)
    {
        var command = new MySqlCommand(sql, connection); command.Parameters.AddWithValue("bot", bot);
        foreach (var (name,value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    public async ValueTask DisposeAsync()
    {
        // A pooled connection may retain session state; explicitly release and never return this owner to the pool.
        MySqlConnection.ClearPool(connection);
        await connection.DisposeAsync();
    }
}
