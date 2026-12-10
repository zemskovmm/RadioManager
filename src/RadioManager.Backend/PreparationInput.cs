using System.Text.RegularExpressions;

namespace RadioManager.Backend;

public static class SubmittedStory
{
    private static readonly Regex ReferencesOnly = new(
        @"\A(?:\s*(?:<https?://[^<>\s]+>|\[[^\]\r\n]*\]\(https?://[^\s]+\)|https?://[^\s]+))+\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string? Text(Topic topic, SubmissionAddressing? addressing)
    {
        PreparationInput.Material(topic, addressing, out _, out var body);
        return body;
    }

    internal static string? WrittenBody(string material) =>
        string.IsNullOrWhiteSpace(material) || ReferencesOnly.IsMatch(material) ? null : material;
}

// A working copy for preparation and comparison. Storage and the presenter keep the original Topic.
internal static class PreparationInput
{
    private const RegexOptions Match = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex PictureLabel = new(@"^(?:attachment|attached file|original image)\s*[:：]\s*", Match);
    private static readonly Regex TelegramCommand = new(@"^/add_news(@[A-Za-z0-9_]+)?(?=\s|$)", Match);
    private static readonly Regex PhotoBasename = new(@"\A[\p{L}\p{N}][\p{L}\p{M}\p{N} _()-]{0,240}\.(?:jpe?g|png|gif|webp|avif|heic|heif|bmp|tiff?)\z", Match);

    internal static bool IsPicture(AttachmentInfo file) => IsPicture(file.Kind, file.MediaType);
    internal static bool IsTelegramPhoto(AttachmentKind kind, string mediaType, string name) =>
        kind == AttachmentKind.OriginalImage && name == "image.jpg" && mediaType == "image/jpeg";
    private static bool IsPicture(AttachmentKind kind, string mediaType) => kind == AttachmentKind.OriginalImage ||
        kind != AttachmentKind.OriginalVoice && mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    // Both the SQL snapshot reader and a loaded Topic contribute the same attachment metadata, never bytes.
    internal sealed class PictureReferences
    {
        internal HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal bool HasLegacyTelegramPhoto { get; private set; }
        internal void Add(AttachmentKind kind, string mediaType, string name, bool noPhotoFilenameAppended)
        {
            // Current Telegram intake copies the caption verbatim: even "Attachment: image.jpg" can be its words.
            if (!IsPicture(kind, mediaType) || noPhotoFilenameAppended && IsTelegramPhoto(kind, mediaType, name)) return;
            Names.Add(name);
            HasLegacyTelegramPhoto |= !noPhotoFilenameAppended && IsTelegramPhoto(kind, mediaType, name);
        }
        internal static PictureReferences From(Topic topic)
        {
            var pictures = new PictureReferences();
            foreach (var file in topic.Attachments) pictures.Add(file.Kind, file.MediaType, file.FileName, topic.NoPhotoFilenameAppended);
            return pictures;
        }
    }

    internal static string Material(Topic topic, SubmissionAddressing? addressing, out bool safeForFallback) =>
        Material(topic, addressing, out safeForFallback, out _);

    internal static string Material(Topic topic, SubmissionAddressing? addressing, out bool safeForFallback, out string? writtenBody)
    {
        var rich = topic.RichSubmission;
        var source = rich?.Text ?? topic.OriginalContent;
        safeForFallback = true;
        var removals = addressing?.RemovalSpans(source, rich is null ? null : topic.OriginalContent, out safeForFallback) ?? [];
        var pictures = PictureReferences.From(topic);
        var material = Clean(source);
        writtenBody = SubmittedStory.WrittenBody(material);
        if (rich is not { Links.Length: > 0 }) return material;

        // Classify what's outside verified labels, not the label's wording. Preserve the UTF-16
        // offsets during this inspection so a routing span still applies at the right position.
        var outside = source.ToCharArray();
        foreach (var link in rich.Links) Array.Fill(outside, ' ', link.Offset, link.Length);
        var unlinked = Clean(new string(outside));
        if (SubmittedStory.WrittenBody(unlinked) is null) { writtenBody = null; material = unlinked; }
        // A label can itself mark its target off air. Do not erase that restriction before
        // the acquisition policy has seen it, even when there are no other submitted words.
        if (ReportArticleLink.HasOffAirNote(rich.Markup) && !ReportArticleLink.HasOffAirNote(material)) return rich.Markup;
        // Only the private working input gains the destinations needed for acquisition. The
        // editable body uses the original words above, and report links use their bound labels.
        return string.Join('\n', rich.Links.Select(l => l.Url).Distinct(StringComparer.Ordinal).Prepend(material));

        string Clean(string text) => WrittenText(SubmissionAddressing.Remove(text, removals), source, topic.SourceUniqueId, pictures);
    }

    internal static Topic ForNews(Topic topic, string material) => topic with {
        OriginalContent = material.ReplaceLineEndings("\n").Trim(), Attachments = topic.Attachments.Where(a => !IsPicture(a)).ToArray() };

    internal static string SearchOriginal(Topic topic) => SearchOriginal(topic.OriginalContent, topic.SourceUniqueId, PictureReferences.From(topic));

    internal static string SearchOriginal(string original, string? sourceUniqueId, PictureReferences pictures)
    {
        if (pictures.Names.Count == 0) return original;
        return WrittenText(original, original, sourceUniqueId, pictures);
    }

    private static string WrittenText(string text, string original, string? sourceUniqueId, PictureReferences pictures)
    {
        var names = pictures.Names;
        if (names.Count == 0) return text;
        var telegram = sourceUniqueId?.StartsWith("telegram:", StringComparison.Ordinal) == true;
        var command = telegram ? TelegramCommand.Match(original.TrimStart()) : null;
        // Both Telegram readers store photo renditions as image.jpg, never a sender filename.
        // Keep the legacy separate JPEG filename trailer, not an arbitrary caption that merely
        // ends in an image extension. Use the original before removal of any routing spans.
        var legacyTrailer = telegram && pictures.HasLegacyTelegramPhoto
            ? original.TrimEnd().ReplaceLineEndings("\n") : "";
        var lastBreak = legacyTrailer.LastIndexOf('\n');
        legacyTrailer = lastBreak >= 0 ? legacyTrailer[(lastBreak + 1)..].Trim() : "";
        bool IsPictureReference(string line)
        {
            line = line.Trim();
            if (command is { Success: true } && line.StartsWith(command.Value, StringComparison.OrdinalIgnoreCase) &&
                line.Length > command.Length && char.IsWhiteSpace(line[command.Length])) line = line[command.Length..].TrimStart();
            var label = PictureLabel.Match(line);
            if (!label.Success) return names.Contains(line) && Regex.IsMatch(line, @"\.[\p{L}\p{N}]{1,16}$");
            var value = line[label.Length..];
            if (value.Length == 0 || names.Contains(value)) return true;
            var quoted = value.Length >= 2 && value[0] == '"' && value[^1] == '"';
            if (quoted) value = value[1..^1];
            if (names.Contains(value)) return true;
            if (!telegram || !pictures.HasLegacyTelegramPhoto || !PhotoBasename.IsMatch(value)) return false;
            if (quoted) return true;
            return line == legacyTrailer && value.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                && value.IndexOf(' ') == value.LastIndexOf(' ');
        }
        // Remove the attachment envelope, not matching words within a story. Slice the original
        // string, including its line endings, spaces, and any extra paragraph breaks.
        var lines = Regex.Matches(text, @"[^\r\n]+").Where(m => !string.IsNullOrWhiteSpace(m.Value)).ToArray();
        int first = 0, last = lines.Length - 1;
        while (first <= last && IsPictureReference(lines[first].Value)) first++;
        while (last >= first && IsPictureReference(lines[last].Value)) last--;
        if (first > last) return "";
        if (first > 0 || last < lines.Length - 1)
        {
            int start = 0, end = text.Length;
            if (first > 0)
            {
                start = lines[first - 1].Index + lines[first - 1].Length;
                if (start < end && text[start] == '\r') start++;
                if (start < end && text[start] == '\n') start++;
            }
            if (last < lines.Length - 1)
            {
                end = lines[last + 1].Index;
                if (end > start && text[end - 1] == '\n') end--;
                if (end > start && text[end - 1] == '\r') end--;
            }
            text = text[start..end];
        }
        if (command is { Success: true } && text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).All(part =>
            part.Equals(command.Value, StringComparison.OrdinalIgnoreCase) || part.Equals(command.Groups[1].Value, StringComparison.OrdinalIgnoreCase))) text = "";
        return text;
    }
}
