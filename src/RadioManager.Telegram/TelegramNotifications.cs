using MySqlConnector;

namespace RadioManager.Telegram;

// Technical outbox, independent of Topic locations. One host owns both loops; each loop has its own DB session.
internal sealed class TelegramNotifications(TelegramSettings settings, TelegramApi api,
    TelegramAccess access, Action<string>? diagnostic = null)
{
    internal TelegramNotifications(TelegramSettings settings, TelegramApi api, Func<IReadOnlyDictionary<long, string>> currentUsers, Action<string>? diagnostic = null)
        : this(settings, api, new TelegramAccess(currentUsers), diagnostic) { }

    internal static async Task RegisterOrigin(TelegramSettings settings, long chat, long message, long sender, string user, CancellationToken stop)
    {
        await using var c = new MySqlConnection(settings.MySql); await c.OpenAsync(stop);
        await using var command = new MySqlCommand("INSERT IGNORE INTO TelegramOrigins (SourceUniqueId,BotId,ChatId,MessageId,SenderId,InternalUser) VALUES (@source,@bot,@chat,@message,@sender,@user)", c);
        command.Parameters.AddWithValue("source", $"telegram:{chat}:{message}"); command.Parameters.AddWithValue("bot", settings.BotId);
        command.Parameters.AddWithValue("chat", chat); command.Parameters.AddWithValue("message", message);
        command.Parameters.AddWithValue("sender", sender); command.Parameters.AddWithValue("user", user);
        await command.ExecuteNonQueryAsync(stop);
    }

    public async Task Run(long owner, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await Drain(owner, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch { diagnostic?.Invoke("notification-retry"); }
            try { await Task.Delay(TimeSpan.FromSeconds(1), stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        }
    }

    internal async Task Drain(long owner, CancellationToken stop)
    {
        await using var c = new MySqlConnection(settings.MySql); await c.OpenAsync(stop);
        async Task Owned()
        {
            await using var cmd = Command("SELECT COALESCE(IS_USED_LOCK(@name)=@owner,0)", ("name", "radiomanager-telegram-" + settings.BotId), ("owner", owner));
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(stop)) != 1) throw new TelegramFailure("poller-ownership-lost");
        }
        MySqlCommand Command(string sql, params (string Name, object? Value)[] values)
        {
            var cmd = new MySqlCommand(sql, c); cmd.Parameters.AddWithValue("bot", settings.BotId);
            foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return cmd;
        }
        async Task Execute(string sql, params (string Name, object? Value)[] values)
        { await using var cmd = Command(sql, values); await cmd.ExecuteNonQueryAsync(stop); }
        await Owned();
        // Only this poller can run delivery. A prior Sending row means the old process stopped between durable intent
        // and durable response; never assume it failed remotely. This also handles failed local result persistence.
        await Execute("UPDATE TelegramCompletionDelivery SET State='Uncertain',Diagnostic='remote-outcome-unknown',UpdatedAt=UTC_TIMESTAMP(6) WHERE BotId=@bot AND State='Sending'");
        await Execute("INSERT IGNORE INTO TelegramCompletionDelivery (AttemptId,BotId) SELECT e.AttemptId,o.BotId FROM ProcessingCompletions e JOIN TelegramOrigins o ON o.SourceUniqueId=e.SourceUniqueId LEFT JOIN TelegramCompletionDelivery d ON d.AttemptId=e.AttemptId WHERE o.BotId=@bot AND d.AttemptId IS NULL ORDER BY e.CompletedAt,e.AttemptId LIMIT 100");
        await using (var throttle = Command("SELECT COUNT(*) FROM TelegramNotificationState WHERE BotId=@bot AND NotBefore>UTC_TIMESTAMP(6)"))
            if (Convert.ToInt32(await throttle.ExecuteScalarAsync(stop)) != 0) return;
        var items = new List<(string Attempt, string? Title, string Folder, long Chat, long Sender, string User, string? Token)>();
        await using (var cmd = Command("SELECT d.AttemptId,e.Title,e.FinalFolder,o.ChatId,o.SenderId,o.InternalUser,r.CallbackToken FROM TelegramCompletionDelivery d JOIN ProcessingCompletions e ON e.AttemptId=d.AttemptId JOIN TelegramOrigins o ON o.SourceUniqueId=e.SourceUniqueId LEFT JOIN TelegramReviewContexts r ON r.AttemptId=e.AttemptId WHERE d.BotId=@bot AND d.State='Pending' AND (d.RetryAt IS NULL OR d.RetryAt<=UTC_TIMESTAMP(6)) ORDER BY e.CompletedAt,d.AttemptId LIMIT 5"))
        await using (var r = await cmd.ExecuteReaderAsync(stop))
            while (await r.ReadAsync(stop)) items.Add((r.GetGuid(0).ToString(), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6)));
        foreach (var item in items)
        {
            stop.ThrowIfCancellationRequested(); await Owned();
            if (!await access.IsCurrentAsync(item.Sender, item.User, stop))
            {
                await Execute("UPDATE TelegramCompletionDelivery SET State='Unauthorized',Diagnostic='sender-no-longer-authorized',UpdatedAt=UTC_TIMESTAMP(6) WHERE AttemptId=@id AND State='Pending'", ("id", item.Attempt));
                continue;
            }
            await Execute("UPDATE TelegramCompletionDelivery SET State='Sending',RetryAt=NULL,UpdatedAt=UTC_TIMESTAMP(6) WHERE AttemptId=@id AND State='Pending'", ("id", item.Attempt));
            // From this durable boundary onward a crash/cancellation is uncertain, including a crash before dispatch.
            var result = await access.IsCurrentAsync(item.Sender, item.User, stop)
                ? await api.Send(item.Chat, Format(item.Title, item.Folder), stop, item.Folder == "Review" ? item.Token : null)
                : new TelegramSendResult("Unauthorized", "sender-no-longer-authorized");
            // Persist a received result despite shutdown. If this write fails, Sending becomes Uncertain on recovery.
            using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var transaction = await c.BeginTransactionAsync(persist.Token);
            await using var save = Command("UPDATE TelegramCompletionDelivery SET State=@state,Diagnostic=@diagnostic,ResponseMessageId=@message,ResponseChatId=@chat,RetryAt=CASE WHEN @delay>0 THEN TIMESTAMPADD(SECOND,@delay,UTC_TIMESTAMP(6)) ELSE NULL END,UpdatedAt=UTC_TIMESTAMP(6) WHERE AttemptId=@id AND State IN ('Sending','Uncertain')",
                ("state", result.State), ("diagnostic", result.Diagnostic), ("message", result.MessageId), ("chat", result.ChatId), ("delay", result.DelaySeconds), ("id", item.Attempt));
            save.Transaction = transaction;
            await save.ExecuteNonQueryAsync(persist.Token);
            await using var pacing = Command("INSERT INTO TelegramNotificationState (BotId,NotBefore) VALUES (@bot,TIMESTAMPADD(SECOND,@seconds,UTC_TIMESTAMP(6))) ON DUPLICATE KEY UPDATE NotBefore=VALUES(NotBefore)", ("seconds", Math.Max(1, result.DelaySeconds)));
            pacing.Transaction = transaction;
            await pacing.ExecuteNonQueryAsync(persist.Token);
            await transaction.CommitAsync(persist.Token);
            if (result.State == "Pending") return; // Bot-wide rejection backoff persists across restarts.
            await Task.Delay(TimeSpan.FromSeconds(1), stop); // Bounded one send/second, including across chats.
        }
    }
    private static string? DisplayCompletionFolder(string folder) => folder switch
    {
        "Inbox" or "Review" or "Duplicates" => folder,
        "ParsingErrors" or "Parsing Errors" => "Parsing Errors",
        _ => null
    };
    internal static bool IsCompletionFolder(string folder) => DisplayCompletionFolder(folder) is not null;
    internal static string Format(string? title, string folder)
    {
        var location = DisplayCompletionFolder(folder) ?? throw new InvalidOperationException("Unknown completion folder.");
        var clean = string.IsNullOrWhiteSpace(title) ? "Untitled news" : new string(title.Where(c => !char.IsControl(c)).ToArray());
        if (string.IsNullOrWhiteSpace(clean)) clean = "Untitled news";
        if (clean.Length > 500) clean = clean[..500];
        if (char.IsHighSurrogate(clean[^1])) clean = clean[..^1];
        return $"{clean}\nFinal location: {location}";
    }
}
