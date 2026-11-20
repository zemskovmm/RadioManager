using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;

namespace RadioManager.Telegram;

// The source lock covers classification, response bookkeeping and creation across duplicate updates.
// It is not a transaction: TopicService retains the atomic external-delivery uniqueness boundary.
internal sealed class TelegramRouting(TelegramSettings settings, TelegramApi api, ITelegramClassifier? classifier,
    TelegramAccess access, Func<JsonElement, string, CancellationToken, Task<(string Outcome, string? User, Guid? Topic)>> create, ITelegramQueryInterpreter? queryInterpreter = null, HybridSearchService? retrieval = null, TelegramMedia? media = null)
{
    internal async Task<(string Outcome, string? User, Guid? Topic)> Route(JsonElement update, long sender, string user, CancellationToken stop)
    {
        var message = update.GetProperty("message");
        var chat = message.GetProperty("chat").GetProperty("id").GetInt64(); var id = message.GetProperty("message_id").GetInt64();
        await using var session = await Session.Open(settings, chat, id, stop);
        await session.Execute("INSERT IGNORE INTO TelegramRouting (BotId,ChatId,MessageId,SenderId,InternalUser,Payload,Token) VALUES (@bot,@chat,@id,@sender,@user,@payload,@token)", stop,
            ("sender", sender), ("user", user), ("payload", update.GetRawText()), ("token", Guid.NewGuid().ToString("N")));
        var row = await session.Read(stop);
        if (row.Sender != sender || row.User != user || !await access.IsCurrentAsync(sender, user, stop))
        { if (media is not null) await media.Release(update, stop); return ("routing-unauthorized", user, null); }
        if (row.Topic is not null) return ("persisted", user, row.Topic);
        using var original = JsonDocument.Parse(row.Payload);
        if (row.Route is null)
        {
            var originalMessage = original.RootElement.GetProperty("message");
            var text = Text(originalMessage, "text") ?? Text(originalMessage, "caption") ?? "";
            var hasMedia = originalMessage.TryGetProperty("photo", out _) || originalMessage.TryGetProperty("voice", out _);
            var derived = hasMedia && media is not null ? await media.Meaning(original.RootElement, stop) : null;
            if (hasMedia && !await access.IsCurrentAsync(sender, user, stop))
            { if (media is not null) await media.Release(original.RootElement, stop); return ("routing-unauthorized", user, null); }
            string route;
            if ((hasMedia && derived is null) || (string.IsNullOrWhiteSpace(text) && !hasMedia) || text.Length > 16384 || (originalMessage.TryGetProperty("forward_origin", out var largeOrigin) && largeOrigin.GetRawText().Length > 4096)) route = "ambiguous";
            else
            {
                if (classifier is null) throw new TelegramFailure("classifier-unavailable");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop); timeout.CancelAfter(TimeSpan.FromSeconds(30));
                // WaitAsync enforces the deadline even for an implementation that ignores cancellation.
                try { route = await classifier.Classify(JsonSerializer.Serialize(new { Text = text, Attribution = originalMessage.TryGetProperty("forward_origin", out var attribution) ? attribution.GetRawText() : null,
                    DerivedMedia = derived, HasImage = originalMessage.TryGetProperty("photo", out _), HasVoice = originalMessage.TryGetProperty("voice", out _) }), timeout.Token).WaitAsync(timeout.Token); }
                catch (OperationCanceledException) { throw; }
                catch { throw new TelegramFailure("classifier-unavailable"); }
                if (route is not ("news" or "query" or "ambiguous")) throw new TelegramFailure("classifier-contract-rejected");
            }
            stop.ThrowIfCancellationRequested();
            await session.Execute("UPDATE TelegramRouting SET Route=@route WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id AND Route IS NULL", stop, ("route", route));
            row = await session.Read(stop);
        }
        if (!await access.IsCurrentAsync(sender, user, stop))
        { if (media is not null) await media.Release(original.RootElement, stop); return ("routing-unauthorized", user, null); }
        if (row.Route == "query") return (await AnswerQuery(session, row, original.RootElement, chat, sender, user, stop), user, null);
        if (row.Decision == "declined") { if (media is not null) await media.Release(original.RootElement, stop); return ("clarification-declined", user, null); }
        if (row.Route == "news" || row.Decision == "confirmed")
        {
            var result = await create(original.RootElement, user, stop);
            if (result.Topic is not null) await session.Execute("UPDATE TelegramRouting SET TopicId=@topic WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id", stop, ("topic", result.Topic.ToString()));
            if (result.Topic is not null && media is not null) await media.Release(original.RootElement, stop);
            return result;
        }
        if (row.Delivery == "Sending")
            await session.Execute("UPDATE TelegramRouting SET Delivery='Uncertain',Diagnostic='remote-outcome-unknown' WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id", stop);
        if (row.Created < DateTime.UtcNow.AddHours(-24)) { if (media is not null) await media.Release(original.RootElement, stop); return ("clarification-expired", user, null); }
        if (row.Delivery != "Pending") return ("clarification-" + row.Delivery.ToLowerInvariant(), user, null);
        if (row.RetryAt is not null && row.RetryAt > DateTime.UtcNow) throw new TelegramFailure("clarification-delayed");
        stop.ThrowIfCancellationRequested();
        await session.Execute("UPDATE TelegramRouting SET Delivery='Sending' WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id", stop);
        var sent = await access.IsCurrentAsync(sender, user, stop)
            ? await api.Send(chat, $"Is message {id} a news submission?", stop, row.Token, clarification: true)
            : new TelegramSendResult("Unauthorized", "sender-unauthorized");
        using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await session.Execute("UPDATE TelegramRouting SET Delivery=@state,Diagnostic=@diagnostic,ResponseMessageId=@response,ResponseChatId=@responseChat,RetryAt=CASE WHEN @delay>0 THEN TIMESTAMPADD(SECOND,@delay,UTC_TIMESTAMP(6)) ELSE NULL END WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id", persist.Token,
            ("state", sent.State), ("diagnostic", sent.Diagnostic), ("response", sent.MessageId), ("responseChat", sent.ChatId), ("delay", sent.DelaySeconds));
        if (sent.State == "Pending") throw new TelegramFailure("clarification-delayed", sent.DelaySeconds);
        return ("clarification-" + sent.State.ToLowerInvariant(), user, null);
    }
    private async Task<string> AnswerQuery(Session session, Row source, JsonElement original, long chat, long sender, string user, CancellationToken stop)
    {
        async Task<QueryRow?> Read()
        {
            await using var command = session.Command("SELECT RequestJson,AnswerText,Delivery,RetryAt FROM TelegramQueries WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id");
            await using var r = await command.ExecuteReaderAsync(stop);
            return await r.ReadAsync(stop) ? new(r.GetString(0),r.IsDBNull(1)?null:r.GetString(1),r.GetString(2),r.IsDBNull(3)?null:r.GetDateTime(3)) : null;
        }
        var query = await Read();
        if (query is null)
        {
            if (queryInterpreter is null) throw new TelegramFailure("query-interpreter-unavailable");
            var message = original.GetProperty("message");
            var text = Text(message,"text") ?? Text(message,"caption") ?? "";
            var hasMedia = message.TryGetProperty("photo", out _) || message.TryGetProperty("voice", out _);
            var derived = hasMedia && media is not null ? await media.Meaning(original, stop) : null;
            if (hasMedia && derived is null) throw new TelegramFailure("query-media-unavailable");
            if (hasMedia && !await access.IsCurrentAsync(sender, user, stop))
            { if (media is not null) await media.Release(original, stop); return "query-unauthorized"; }
            RadioQuery request;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop); deadline.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                request = await queryInterpreter.Interpret(JsonSerializer.Serialize(new { Text = text, DerivedMedia = derived }), deadline.Token).WaitAsync(deadline.Token);
                // Even substitute implementations cannot bypass the closed backend schema.
                request = RadioQuery.Parse(request.ToJson());
            }
            catch (OperationCanceledException) { throw; }
            catch { throw new TelegramFailure("query-interpreter-unavailable"); }
            stop.ThrowIfCancellationRequested();
            await session.Execute("INSERT INTO TelegramQueries (BotId,ChatId,MessageId,RequestJson) VALUES (@bot,@chat,@id,@request)",stop,("request",request.ToJson()));
            query = (await Read())!;
        }
        if (media is not null) await media.Release(original, stop);
        if (query.Delivery == "Sending")
        {
            await session.Execute("UPDATE TelegramQueries SET Delivery='Uncertain',Diagnostic='remote-outcome-unknown' WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id",stop);
            return "query-uncertain";
        }
        if (query.Delivery != "Pending") return "query-" + query.Delivery.ToLowerInvariant();
        async Task<bool> Authorized()
        {
            if (source.Sender == sender && source.User == user && await access.IsCurrentAsync(sender, user, stop)) return true;
            await session.Execute("UPDATE TelegramQueries SET Delivery='Unauthorized',Diagnostic='sender-unauthorized' WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id",stop);
            return false;
        }
        if (!await Authorized()) return "query-unauthorized";
        if (query.Answer is null)
        {
            var answer = await new RadioQueryService(settings.MySql, retrieval).AnswerAsync(RadioQuery.Parse(query.Request),stop);
            stop.ThrowIfCancellationRequested();
            await session.Execute("UPDATE TelegramQueries SET AnswerText=@answer,SnapshotAt=UTC_TIMESTAMP(6) WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id AND AnswerText IS NULL",stop,("answer",answer));
            query = (await Read())!;
        }
        if (query.RetryAt > DateTime.UtcNow) throw new TelegramFailure("query-delayed");
        stop.ThrowIfCancellationRequested();
        await session.Execute("UPDATE TelegramQueries SET Delivery='Sending' WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id",stop);
        if (!await Authorized()) return "query-unauthorized";
        var sent = await api.Send(chat,query.Answer!,stop,timeout:TimeSpan.FromSeconds(5));
        using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await session.Execute("UPDATE TelegramQueries SET Delivery=@state,Diagnostic=@diagnostic,ResponseMessageId=@response,ResponseChatId=@responseChat,RetryAt=CASE WHEN @delay>0 THEN TIMESTAMPADD(SECOND,@delay,UTC_TIMESTAMP(6)) ELSE NULL END WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id",persist.Token,
            ("state",sent.State),("diagnostic",sent.Diagnostic),("response",sent.MessageId),("responseChat",sent.ChatId),("delay",sent.DelaySeconds));
        if (sent.State == "Pending") throw new TelegramFailure("query-delayed",sent.DelaySeconds);
        return "query-" + sent.State.ToLowerInvariant();
    }
    private sealed record QueryRow(string Request,string? Answer,string Delivery,DateTime? RetryAt);
    internal async Task<(string Outcome, string? User, Guid? Topic)> Callback(JsonElement callback, CancellationToken stop)
    {
        var data = Text(callback, "data"); var query = Text(callback, "id");
        string outcome = "invalid"; string? user = null; Guid? topic = null;
        var hasSender = TelegramAccess.TrySender(callback, out var senderId);
        var validQuery = query is { Length: > 0 and <= 128 } && !query.Any(char.IsControl);
        async Task Feedback(string result)
        {
            if (!validQuery || !hasSender || result == "unauthorized") return;
            try
            {
                if (await access.UserAsync(senderId, stop) is { } current && (user is null || current == user))
                    await api.Call("answerCallbackQuery", new { callback_query_id = query, text = result == "confirmed" ? "News saved in Raw Input." : result == "declined" ? "Not saved as news." : "Not applied: " + result + ".", show_alert = true, cache_time = 0 }, stop);
            }
            catch { }
        }
        await using var receipts = new MySqlConnection(settings.MySql); await receipts.OpenAsync(stop);
        async Task Receipt(string result)
        {
            if (!validQuery) return;
            await using var save = new MySqlCommand("UPDATE TelegramClarificationActions SET Outcome=@outcome WHERE BotId=@bot AND CallbackId=@query", receipts);
            save.Parameters.AddWithValue("bot",settings.BotId); save.Parameters.AddWithValue("query",query);save.Parameters.AddWithValue("outcome",result);await save.ExecuteNonQueryAsync(stop);
        }
        if (validQuery)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callback.GetRawText())));
            await using var insert = new MySqlCommand("INSERT IGNORE INTO TelegramClarificationActions (BotId,CallbackId,PayloadHash) VALUES (@bot,@query,@hash)",receipts);
            insert.Parameters.AddWithValue("bot",settings.BotId);insert.Parameters.AddWithValue("query",query);insert.Parameters.AddWithValue("hash",hash);await insert.ExecuteNonQueryAsync(stop);
            await using var read = new MySqlCommand("SELECT PayloadHash,Outcome FROM TelegramClarificationActions WHERE BotId=@bot AND CallbackId=@query",receipts);
            read.Parameters.AddWithValue("bot",settings.BotId);read.Parameters.AddWithValue("query",query);
            await using var r=await read.ExecuteReaderAsync(stop);await r.ReadAsync(stop);
            if(r.GetString(0)!=hash) { await Feedback("invalid"); return ("clarification-invalid",null,null); }
            if(!r.IsDBNull(1) && r.GetString(1)!="confirmed-pending") { await Feedback("already-handled"); return ("clarification-already-handled",null,null); }
        }
        if (query is { Length: > 0 and <= 128 } && !query.Any(char.IsControl) && data is { Length: 37 } && data.StartsWith("cl:", StringComparison.Ordinal) && data[35] == ':' && data[36] is 'a' or 'r' &&
            !callback.TryGetProperty("inline_message_id", out _) && !callback.TryGetProperty("game_short_name", out _) && hasSender &&
            callback.TryGetProperty("message",out var report) && report.ValueKind == JsonValueKind.Object && report.TryGetProperty("from",out var author) && Number(author,"id",out var bot) && bot == settings.BotId &&
            author.TryGetProperty("is_bot",out var isBot) && isBot.ValueKind == JsonValueKind.True && Number(report,"message_id",out var response) &&
            report.TryGetProperty("chat",out var chat) && Number(chat,"id",out var chatId))
        {
            await using var lookup = new MySqlConnection(settings.MySql); await lookup.OpenAsync(stop);
            await using var command = new MySqlCommand("SELECT MessageId FROM TelegramRouting WHERE BotId=@bot AND ChatId=@chat AND Token=@token", lookup);
            command.Parameters.AddWithValue("bot",settings.BotId); command.Parameters.AddWithValue("chat",chatId); command.Parameters.AddWithValue("token",data.Substring(3,32));
            var value = await command.ExecuteScalarAsync(stop);
            if (value is not null)
            {
                var id = Convert.ToInt64(value);
                string? payload = null;
                await using (var session = await Session.Open(settings,chatId,id,stop))
                {
                    var row = await session.Read(stop);
                    user = await access.UserAsync(senderId, stop);
                    if (row.Sender != senderId || user != row.User) outcome = "unauthorized";
                    else if (row.Delivery != "Sent" || row.Response != response || row.ResponseChat != chatId || row.Route != "ambiguous" || row.Created < DateTime.UtcNow.AddHours(-24)) outcome = "stale";
                    else if (row.Decision == "declined" || row.Topic is not null) outcome = "already-handled";
                    else
                    {
                        // Once confirmed, a conflicting replay can never decline or replace it.
                        var decision = row.Decision ?? (data[36] == 'a' ? "confirmed" : "declined");
                        await session.Execute("UPDATE TelegramRouting SET Decision=@decision WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id AND Decision IS NULL", stop,("decision",decision));
                        outcome = decision;
                        await Receipt(decision == "confirmed" ? "confirmed-pending" : decision);
                        if (decision == "confirmed") payload = row.Payload;
                        else if (media is not null) { using var declined = JsonDocument.Parse(row.Payload); await media.Release(declined.RootElement, stop); }
                    }
                }
                if (payload is not null)
                {
                    using var original = JsonDocument.Parse(payload);
                    var result = await Route(original.RootElement,senderId,user!,stop); topic = result.Topic;
                    outcome = topic is not null ? "confirmed" : result.Outcome;
                }
            }
        }
        await Receipt(outcome);
        await Feedback(outcome);
        return ("clarification-" + outcome,user,topic);
    }
    private static string? Text(JsonElement e,string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key,out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Number(JsonElement e,string key,out long n) { n=0; return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key,out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out n); }
    private sealed record Row(long Sender,string User,string Payload,string? Route,string Token,string? Decision,Guid? Topic,string Delivery,long? Response,long? ResponseChat,DateTime Created,DateTime? RetryAt);
    private sealed class Session(MySqlConnection connection,long bot,long chat,long id,string name) : IAsyncDisposable
    {
        internal static async Task<Session> Open(TelegramSettings settings,long chat,long id,CancellationToken stop)
        {
            var c = new MySqlConnection(settings.MySql); await c.OpenAsync(stop);
            var name = "rmroute-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(c.Database + ":" + settings.BotId + ":" + chat + ":" + id)))[..48];
            var session = new Session(c,settings.BotId,chat,id,name);
            try { await using var cmd = session.Command("SELECT GET_LOCK(@name,10)",("name",name)); if(Convert.ToInt32(await cmd.ExecuteScalarAsync(stop))!=1) throw new TelegramFailure("routing-busy"); return session; }
            catch { await session.DisposeAsync(); throw; }
        }
        internal MySqlCommand Command(string sql,params (string,object?)[] values)
        {
            var c=new MySqlCommand(sql,connection); c.Parameters.AddWithValue("bot",bot);c.Parameters.AddWithValue("chat",chat);c.Parameters.AddWithValue("id",id);
            foreach(var (key,value) in values)c.Parameters.AddWithValue(key,value??DBNull.Value);return c;
        }
        internal async Task Execute(string sql,CancellationToken stop,params (string,object?)[] values) { await using var c=Command(sql,values);await c.ExecuteNonQueryAsync(stop); }
        internal async Task<Row> Read(CancellationToken stop)
        {
            await using var c=Command("SELECT SenderId,InternalUser,Payload,Route,Token,Decision,TopicId,Delivery,ResponseMessageId,ResponseChatId,CreatedAt,RetryAt FROM TelegramRouting WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id");
            await using var r=await c.ExecuteReaderAsync(stop); if(!await r.ReadAsync(stop))throw new TelegramFailure("routing-context-unavailable");
            return new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),r.IsDBNull(6)?null:r.GetGuid(6),r.GetString(7),r.IsDBNull(8)?null:r.GetInt64(8),r.IsDBNull(9)?null:r.GetInt64(9),r.GetDateTime(10),r.IsDBNull(11)?null:r.GetDateTime(11));
        }
        public async ValueTask DisposeAsync() { try { await using var cmd=Command("SELECT RELEASE_LOCK(@name)",("name",name));await cmd.ExecuteScalarAsync(); } finally { MySqlConnection.ClearPool(connection);await connection.DisposeAsync(); } }
    }
}
