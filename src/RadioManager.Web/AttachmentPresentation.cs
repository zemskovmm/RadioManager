namespace RadioManager.Web;
public static class AttachmentPresentation
{
    public static string? InlineMedia(string value) => value.ToLowerInvariant() switch
    {
        "image/png" => "image/png", "image/jpeg" => "image/jpeg", "image/gif" => "image/gif", "image/webp" => "image/webp",
        "audio/ogg" => "audio/ogg", "audio/mpeg" => "audio/mpeg", "audio/wav" => "audio/wav", "audio/mp4" => "audio/mp4", "audio/webm" => "audio/webm", _ => null
    };
    public static string Extension(string? media) => media switch { "image/png" => ".png", "image/jpeg" => ".jpg", "image/gif" => ".gif", "image/webp" => ".webp", "audio/ogg" => ".ogg", "audio/mpeg" => ".mp3", "audio/wav" => ".wav", "audio/mp4" => ".m4a", "audio/webm" => ".webm", _ => ".bin" };
}
