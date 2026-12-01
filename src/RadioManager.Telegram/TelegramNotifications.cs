using MySqlConnector;

namespace RadioManager.Telegram;

// One paced sender for both phases. Editorial completion and Telegram transport outcomes are independent.
internal sealed class TelegramNotifications(TelegramSettings settings, TelegramApi api,
    TelegramAccess access, Action<string>? diagnostic = null)
{
    internal TelegramNotifications(TelegramSettings settings, TelegramApi api, Func<IReadOnlyDictionary<long, string>> currentUsers, Action<string>? diagnostic = null)
        : this(settings, api, new TelegramAccess(currentUsers), diagnostic) { }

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

    private const string ReadyBinding = """
        TelegramCompletionDelivery d
        LEFT JOIN ProcessingCompletions e ON e.AttemptId=d.AttemptId
        LEFT JOIN TelegramOrigins o ON o.SourceUniqueId=e.SourceUniqueId AND o.BotId=d.BotId AND o.ChatId<>0 AND o.MessageId>0
            AND o.SenderId>0 AND o.SourceUniqueId=CONCAT('telegram:',o.ChatId,':',o.MessageId)
        LEFT JOIN Topics t ON t.Id=e.TopicId AND t.SourceUniqueId=e.SourceUniqueId
        LEFT JOIN TelegramSubmissionReceipts s ON s.TopicId=e.TopicId
        """;

    // Cutover never discovers a legacy outbox row. An existing pending row is eligible only for the first ready
    // snapshot, and not when any other ready report already has a sent, denied, or unknown remote outcome.

    private const string ReceiptBinding = """
        FROM TelegramSubmissionReceipts s JOIN TelegramOrigins o ON o.BotId=s.BotId AND o.ChatId=s.ChatId AND o.MessageId=s.MessageId
            AND o.SourceUniqueId=CONCAT('telegram:',s.ChatId,':',s.MessageId) AND o.SenderId>0
        JOIN Topics t ON t.Id=s.TopicId AND t.SourceUniqueId=o.SourceUniqueId
        """;

    internal async Task Drain(long owner, CancellationToken stop)
    {
        var sql = new MySqlConnectionStringBuilder(settings.MySql) { Pooling = false };
        await using var c = new MySqlConnection(sql.ConnectionString); await c.OpenAsync(stop);
        var ownerLock = TelegramInbox.OwnerLock(settings.BotId);
        var senderLock = ownerLock + "-send";
        async Task Owned()
        {
            await using var cmd = Command("SELECT COALESCE(IS_USED_LOCK(@name)=@owner,0)", ("name", ownerLock), ("owner", owner));
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(stop)) != 1) throw new TelegramFailure("poller-ownership-lost");
        }
        MySqlCommand Command(string statement, params (string Name, object? Value)[] values)
        {
            var cmd = new MySqlCommand(statement, c); cmd.Parameters.AddWithValue("bot", settings.BotId);
            foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return cmd;
        }
        async Task Execute(string statement)
        { await using var cmd = Command(statement); await cmd.ExecuteNonQueryAsync(stop); }

        await Owned();
        // Keep simultaneous drains of the same owner from recovering each other's actively Sending rows.
        // This private, non-pooled session releases the lock on disposal even after cancellation or error.
        await using (var gate = Command("SELECT GET_LOCK(@name,0)", ("name", senderLock)))
            if (Convert.ToInt32(await gate.ExecuteScalarAsync(stop)) != 1) return;
        await Owned();
        foreach (var table in new[] { "TelegramSubmissionReceipts", "TelegramCompletionDelivery" })
            await Execute($"UPDATE {table} SET State='Uncertain',Diagnostic='remote-outcome-unknown',UpdatedAt=UTC_TIMESTAMP(6) WHERE BotId=@bot AND State='Sending'");

        await Execute("""
            INSERT INTO TelegramCompletionDelivery (AttemptId,BotId)
            SELECT e.AttemptId,s.BotId
            """ + " " + ReceiptBinding + " " + """
            JOIN ProcessingCompletions e ON e.AttemptId=s.ReadyAttemptId AND e.TopicId=s.TopicId AND e.SourceUniqueId=o.SourceUniqueId
            LEFT JOIN TelegramCompletionDelivery d ON d.AttemptId=e.AttemptId
            WHERE s.BotId=@bot AND e.FinalFolder IN ('Inbox','Review') AND d.AttemptId IS NULL
            ORDER BY e.CompletedAt,e.AttemptId LIMIT 100
            """);

        // Leave already-settled historical rows/snapshots untouched. Suppress only unsent rows that cannot be ready work.
        await Execute("UPDATE " + ReadyBinding + " " + """
            LEFT JOIN ProcessingCompletions other ON s.TopicId IS NULL AND other.SourceUniqueId=e.SourceUniqueId AND other.TopicId=e.TopicId
                AND other.FinalFolder IN ('Inbox','Review') AND other.AttemptId<>e.AttemptId
            LEFT JOIN TelegramCompletionDelivery settled ON settled.AttemptId=other.AttemptId AND settled.BotId=d.BotId
                AND settled.State IN ('Sent','Uncertain','Unauthorized','Denied')
            SET d.Diagnostic=CASE WHEN s.State='Unauthorized' THEN 'sender-no-longer-authorized' ELSE 'superseded-completion' END,
                d.State=CASE WHEN s.State='Unauthorized' THEN 'Unauthorized' ELSE 'Rejected' END,
                d.RetryAt=NULL,d.UpdatedAt=UTC_TIMESTAMP(6)
            WHERE d.BotId=@bot AND d.State='Pending' AND (
                e.AttemptId IS NULL OR o.SourceUniqueId IS NULL OR t.Id IS NULL OR e.FinalFolder NOT IN ('Inbox','Review') OR
                (s.TopicId IS NOT NULL AND (s.BotId<>o.BotId OR s.ChatId<>o.ChatId OR s.MessageId<>o.MessageId OR
                    NOT (s.ReadyAttemptId<=>e.AttemptId) OR s.State='Unauthorized')) OR
                (s.TopicId IS NULL AND (settled.AttemptId IS NOT NULL OR EXISTS (
                    SELECT 1 FROM ProcessingCompletions prior WHERE prior.SourceUniqueId=e.SourceUniqueId AND prior.TopicId=e.TopicId
                    AND prior.FinalFolder IN ('Inbox','Review')
                    AND (prior.CompletedAt<e.CompletedAt OR (prior.CompletedAt=e.CompletedAt AND prior.AttemptId<e.AttemptId)))))
            )
            """);
        await using (var throttle = Command("SELECT EXISTS (SELECT 1 FROM TelegramNotificationState WHERE BotId=@bot AND NotBefore>UTC_TIMESTAMP(6))"))
            if (Convert.ToBoolean(await throttle.ExecuteScalarAsync(stop))) return;

        var items = new List<Delivery>();
        await using (var select = Command("""
            SELECT NULL AS AttemptId,s.TopicId,NULL AS Title,NULL AS Folder,o.ChatId,o.MessageId,o.SenderId,o.InternalUser,s.UpdatedAt AS SortAt
            """ + " " + ReceiptBinding + " " + """
            WHERE s.BotId=@bot AND s.State='Pending' AND (s.RetryAt IS NULL OR s.RetryAt<=UTC_TIMESTAMP(6))
            UNION ALL
            SELECT e.AttemptId,e.TopicId,e.Title,e.FinalFolder,o.ChatId,o.MessageId,o.SenderId,o.InternalUser,e.CompletedAt FROM
            """ + " " + ReadyBinding + " " + """
            WHERE d.BotId=@bot AND d.State='Pending' AND (d.RetryAt IS NULL OR d.RetryAt<=UTC_TIMESTAMP(6))
                AND e.FinalFolder IN ('Inbox','Review') AND o.SourceUniqueId IS NOT NULL AND t.Id IS NOT NULL
                AND (s.TopicId IS NULL OR (s.BotId=o.BotId AND s.ChatId=o.ChatId AND s.MessageId=o.MessageId
                    AND s.ReadyAttemptId=e.AttemptId AND s.State IN ('Sent','Rejected','Uncertain')))
            ORDER BY SortAt,MessageId,AttemptId LIMIT 5
            """))
        await using (var r = await select.ExecuteReaderAsync(stop))
            while (await r.ReadAsync(stop)) items.Add(new(r.IsDBNull(0) ? null : r.GetGuid(0), r.GetGuid(1),
                r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt64(4), r.GetInt64(5),
                r.GetInt64(6), r.GetString(7)));

        foreach (var item in items)
        {
            await Owned();
            var receipt = item.Attempt is null;
            var table = receipt ? "TelegramSubmissionReceipts" : "TelegramCompletionDelivery";
            var key = receipt ? "ChatId=@sourceChat AND MessageId=@sourceMessage AND TopicId=@topic" : "AttemptId=@attempt";
            MySqlCommand Item(string statement) => Command(statement,
                ("sourceChat", item.Chat), ("sourceMessage", item.OriginalMessage), ("topic", item.Topic.ToString()), ("attempt", item.Attempt?.ToString()));
            var denied = new TelegramSendResult("Unauthorized", "sender-no-longer-authorized");

            async Task<bool> Write(TelegramSendResult result, string previous, bool pace, CancellationToken ct)
            {
                await using var transaction = await c.BeginTransactionAsync(ct);
                await using var save = Item($"""
                    UPDATE {table} SET State=@state,Diagnostic=@diagnostic,ResponseMessageId=@responseMessage,ResponseChatId=@responseChat,
                        RetryAt=IF(@delay>0,TIMESTAMPADD(SECOND,@delay,UTC_TIMESTAMP(6)),NULL),UpdatedAt=UTC_TIMESTAMP(6)
                    WHERE BotId=@bot AND {key} AND State=@previous
                    """);
                save.Parameters.AddWithValue("state", result.State); save.Parameters.AddWithValue("diagnostic", (object?)result.Diagnostic ?? DBNull.Value);
                save.Parameters.AddWithValue("responseMessage", (object?)result.MessageId ?? DBNull.Value); save.Parameters.AddWithValue("responseChat", (object?)result.ChatId ?? DBNull.Value);
                save.Parameters.AddWithValue("delay", result.DelaySeconds); save.Parameters.AddWithValue("previous", previous);
                save.Transaction = transaction;
                if (await save.ExecuteNonQueryAsync(ct) != 1) return false;
                if (!receipt && result.State == "Sending")
                {
                    // A never-delivered legacy token must not become bound to the new plain message.
                    // Already-sent legacy attempts do not pass the Pending-to-Sending claim above.
                    await using var retire = Item("DELETE FROM TelegramReviewContexts WHERE AttemptId=@attempt");
                    retire.Transaction = transaction;
                    await retire.ExecuteNonQueryAsync(ct);
                }
                if (pace)
                {
                    await using var pacing = Command("""
                        INSERT INTO TelegramNotificationState (BotId,NotBefore) VALUES (@bot,TIMESTAMPADD(SECOND,@seconds,UTC_TIMESTAMP(6)))
                        ON DUPLICATE KEY UPDATE NotBefore=GREATEST(COALESCE(NotBefore,VALUES(NotBefore)),VALUES(NotBefore))
                        """, ("seconds", Math.Max(1, result.DelaySeconds)));
                    pacing.Transaction = transaction;
                    await pacing.ExecuteNonQueryAsync(ct);
                }
                await transaction.CommitAsync(ct);
                return true;
            }

            if (!await access.IsCurrentAsync(item.Sender, item.User, stop))
            {
                await Write(denied, "Pending", false, stop);
                continue;
            }
            var text = receipt ? TelegramSubmission.Accepted : TelegramSubmission.Ready(item.Title, item.Folder!, item.Topic, settings.PublicOrigin);
            // A crash after durable intent cannot establish the remote outcome, even if dispatch hadn't started.
            if (!await Write(new("Sending", null), "Pending", true, stop)) continue;
            var result = denied;
            if (await access.IsCurrentAsync(item.Sender, item.User, stop))
            {
                await Owned();
                result = await api.Send(item.Chat, text, stop, replyTo: item.OriginalMessage);
            }
            using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Write(result, "Sending", true, persist.Token);
            if (result.State == "Pending") return; // Bot-wide retry remains in force across restart and both phases.
            await Task.Delay(TimeSpan.FromSeconds(1), stop);
        }
    }

    private sealed record Delivery(Guid? Attempt, Guid Topic, string? Title, string? Folder, long Chat, long OriginalMessage,
        long Sender, string User);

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
