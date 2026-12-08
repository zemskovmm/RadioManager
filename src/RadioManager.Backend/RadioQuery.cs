using System.Text.Json;

namespace RadioManager.Backend;

// A closed, read-only capability contract. SQL and recipients are never model output.
public sealed record RadioQuery(string Operation, string? Text)
{
    public const string Guidance = "I can search Radio Manager material, locate a topic by title or ID, count prepared Inbox/current-episode topics, or show separate Raw Input and Processing counts. Please specify one of these and include search words or a topic title/ID when needed.";

    public static RadioQuery Parse(string json)
    {
        if (json.Length is 0 or > 2048) throw new ArgumentException("Query contract rejected.");
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
            var fields = doc.RootElement.EnumerateObject().ToArray();
            if (fields.Length != 2 || fields.Count(f => f.Name == "operation") != 1 || fields.Count(f => f.Name == "text") != 1) throw new ArgumentException();
            var operation = doc.RootElement.GetProperty("operation").GetString();
            var text = doc.RootElement.GetProperty("text").GetString();
            if (operation is not ("search" or "locate" or "inbox_count" or "current_episode_count" or "processing_counts" or "unsupported")) throw new ArgumentException();
            if (operation is "search" or "locate")
            {
                if (string.IsNullOrWhiteSpace(text) || text.Length > 256 || text.Any(char.IsControl) || !text.Any(char.IsLetterOrDigit)) throw new ArgumentException();
            }
            else if (text is not null) throw new ArgumentException();
            return new(operation, text);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        { throw new ArgumentException("Query contract rejected."); }
    }
    public string ToJson() => JsonSerializer.Serialize(new { operation = Operation, text = Text });
}
