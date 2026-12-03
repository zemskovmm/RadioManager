using System.Security.Cryptography;
using System.Text;
using MySqlConnector;
using RadioManager.Storage;

namespace RadioManager.Backend;

// A decision follows the exact saved title, not a particular attachment, caption or location.
internal sealed record ReportHeadline(Guid TopicId, string TitleHash, bool IncludeTitle)
{
    internal static string Key(Guid id) => "report-headline:" + id.ToString("D");
    private static string Hash(string title) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(title.Trim())));
    internal bool MatchesTitle(string title) => !string.IsNullOrWhiteSpace(title) && TitleHash == Hash(title);
    internal bool Matches(Topic topic) => TopicId == topic.Id && topic.Title is string title && MatchesTitle(title);
    internal bool IsValid => TopicId != Guid.Empty && TitleHash is { Length: 64 } && TitleHash.All(char.IsAsciiHexDigitUpper);

    // Keep a private provenance record even for a submission that never had a title.
    internal static ReportHeadline? For(Guid id, string? title, bool include) => include && string.IsNullOrWhiteSpace(title) ? null : new(id, Hash(title ?? ""), include);
    // Null leaves the existing decision bound to its original title. A different title
    // without matching public provenance cannot appear in the listener follow-up.
    internal static ReportHeadline? FromEdit(Topic before, EditTopic edit, ReportHeadline? previous)
    {
        var sameTitle = before.Title?.Trim() == edit.Title?.Trim();
        var known = previous?.Matches(before) == true;
        if (sameTitle && known) return null;
        if (TextPreparationService.IsSubmissionOnly(edit.FinalContent))
            return For(before.Id, string.IsNullOrWhiteSpace(edit.Title) ? before.Title : edit.Title, false);
        if (TextPreparationService.IsSubmissionOnly(before.FinalContent)) return For(before.Id, before.Title, false);
        if (sameTitle) return null;
        // Clearing an unclassified older title must not turn its next edit into a first title.
        if (string.IsNullOrWhiteSpace(edit.Title)) return previous is null ? For(before.Id, before.Title, false) : null;
        var firstTitle = previous is null && string.IsNullOrWhiteSpace(before.Title);
        return firstTitle || (known && previous is { IncludeTitle: true }) ? For(before.Id, edit.Title, true) : null;
    }

    internal void Save(WorkspaceTransaction tx) => tx.Set(Key(TopicId), this);

    internal static async Task<ReportHeadline?> ReadAsync(MySqlConnection c, MySqlTransaction tx, Guid id, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand("SELECT TitleHash,IncludeTitle FROM ReportHeadlines WHERE TopicId=@id", c, tx);
        cmd.Parameters.AddWithValue("id", id.ToString());
        await using var row = await cmd.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) ? new(id, row.GetString(0), row.GetBoolean(1)) : null;
    }

    internal async Task SaveAsync(MySqlConnection c, MySqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand("""
            INSERT INTO ReportHeadlines (TopicId,TitleHash,IncludeTitle) VALUES (@id,@hash,@include)
            ON DUPLICATE KEY UPDATE TitleHash=@hash, IncludeTitle=@include
            """, c, tx);
        cmd.Parameters.AddWithValue("id", TopicId.ToString()); cmd.Parameters.AddWithValue("hash", TitleHash);
        cmd.Parameters.AddWithValue("include", IncludeTitle);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
