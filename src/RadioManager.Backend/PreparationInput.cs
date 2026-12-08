using System.Text.RegularExpressions;

namespace RadioManager.Backend;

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
            if (!IsPicture(kind, mediaType)) return;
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

    internal static Topic ForNews(Topic topic, string submission)
    {
        var text = submission.ReplaceLineEndings("\n").Trim();
        var pictures = PictureReferences.From(topic);
        return topic with { OriginalContent = WrittenText(text, topic.OriginalContent, topic.SourceUniqueId, pictures),
            Attachments = pictures.Names.Count == 0 ? topic.Attachments : topic.Attachments.Where(a => !IsPicture(a)).ToArray() };
    }

    internal static string SearchOriginal(Topic topic) => SearchOriginal(topic.OriginalContent, topic.SourceUniqueId, PictureReferences.From(topic));

    internal static string SearchOriginal(string original, string? sourceUniqueId, PictureReferences pictures)
    {
        if (pictures.Names.Count == 0) return original;
        var text = original.ReplaceLineEndings("\n").Trim();
        var written = WrittenText(text, original, sourceUniqueId, pictures);
        // Incidental whitespace alone must not change previously indexed material.
        return written == text ? original : written;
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
        text = string.Join('\n', text.Split('\n').Where(line => !IsPictureReference(line))).Trim();
        if (command is { Success: true } && text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).All(part =>
            part.Equals(command.Value, StringComparison.OrdinalIgnoreCase) || part.Equals(command.Groups[1].Value, StringComparison.OrdinalIgnoreCase))) text = "";
        return text;
    }
}
