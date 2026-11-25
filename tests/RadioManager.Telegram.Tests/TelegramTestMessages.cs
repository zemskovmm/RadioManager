using System.Text.Json;
using System.Text.Json.Nodes;

internal static class TelegramTestMessages
{
    internal static JsonElement[] Thread(ControlledTelegram server, long chat, long message) => server.Sent.Where(body =>
        body.GetProperty("chat_id").GetInt64() == chat && body.TryGetProperty("reply_parameters", out var reply) &&
        reply.GetProperty("message_id").GetInt64() == message).ToArray();

    internal static bool IsThreadedPlain(JsonElement body) =>
        !body.GetProperty("reply_parameters").GetProperty("allow_sending_without_reply").GetBoolean() &&
        !body.TryGetProperty("parse_mode", out _) && body.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean();

    internal static bool IsReceipt(JsonElement body) => IsThreadedPlain(body) &&
        body.GetProperty("text").GetString() == "Submission accepted." && !body.TryGetProperty("reply_markup", out _);

    // Keep existing group-flow fixtures eligible without discarding hidden links or media.
    internal static JsonElement Tag(JsonElement update)
    {
        var node = JsonNode.Parse(update.GetRawText())!;
        var message = node["message"]!;
        var field = message["text"] is null ? "caption" : "text";
        var text = message[field]?.GetValue<string>() ?? "";
        message[field] = text + " @test_bot";
        var entities = (JsonArray)(message[field == "text" ? "entities" : "caption_entities"] ??= new JsonArray());
        entities.Add(JsonSerializer.SerializeToNode(new { type = "mention", offset = text.Length + 1, length = 9 }));
        return JsonSerializer.SerializeToElement(node);
    }
}
