using System.Text.Json;
using System.Text.Json.Nodes;

internal static class TelegramTestMessages
{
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
