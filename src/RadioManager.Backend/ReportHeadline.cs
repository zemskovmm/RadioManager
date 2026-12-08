namespace RadioManager.Backend;

// Read-only compatibility with report-headline records in existing workspace backups.
internal sealed record ReportHeadline(Guid TopicId, string TitleHash, bool IncludeTitle)
{
    internal static string Key(Guid id) => "report-headline:" + id.ToString("D");
    internal bool IsValid => TopicId != Guid.Empty && TitleHash is { Length: 64 } && TitleHash.All(char.IsAsciiHexDigitUpper);
}
