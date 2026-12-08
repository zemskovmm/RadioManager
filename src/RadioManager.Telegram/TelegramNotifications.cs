namespace RadioManager.Telegram;

// Shared plain-text formatting for Azure ready replies and retained archive deliveries.
internal static class TelegramNotifications
{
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
