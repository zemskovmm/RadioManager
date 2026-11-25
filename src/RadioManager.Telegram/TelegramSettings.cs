using System.Text.Json;
using System.Text.RegularExpressions;
using MySqlConnector;
using RadioManager.Backend;

namespace RadioManager.Telegram;

internal sealed record TelegramSettings(string Token, long BotId, string MySql, string Attachments, IReadOnlyDictionary<long, string> Approved, Uri PublicOrigin)
{
    public static TelegramSettings Read(Func<string, string?> read)
    {
        string Need(string key) => read(key) is { Length: > 0 } value ? value : throw new ArgumentException("Required private intake configuration is absent.");
        try
        {
            var token = Need("RADIOMANAGER_TELEGRAM_TOKEN");
            if (!Regex.IsMatch(token, @"^[1-9][0-9]{0,15}:[A-Za-z0-9_-]{20,128}$")) throw new ArgumentException();
            var id = long.Parse(token.Split(':')[0], System.Globalization.CultureInfo.InvariantCulture);
            var mysql = Need("RADIOMANAGER_MYSQL");
            if (string.IsNullOrWhiteSpace(new MySqlConnectionStringBuilder(mysql).Database)) throw new ArgumentException();
            var root = Need("RADIOMANAGER_ATTACHMENTS");
            if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root)) throw new ArgumentException();
            var users = ReadUsers(Need("RADIOMANAGER_TELEGRAM_USERS"));
            var origin = PresenterLinks.ReadOrigin(Need("RadioManager__PublicOrigin")) ?? throw new ArgumentException();
            return new(token, id, mysql, root, users, origin);
        }
        catch { throw new ArgumentException("Invalid private intake configuration; details suppressed."); }
    }
    internal static IReadOnlyDictionary<long, string> ReadUsers(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var users = new Dictionary<long, string>();
        foreach (var item in doc.RootElement.EnumerateObject())
        {
            if (!long.TryParse(item.Name, out var user) || user <= 0 || item.Value.ValueKind != JsonValueKind.String ||
                item.Value.GetString() is not { } name || !Regex.IsMatch(name, @"^[A-Za-z0-9][A-Za-z0-9._@-]{0,127}$") || !users.TryAdd(user, name)) throw new ArgumentException();
        }
        if (users.Count is < 1 or > 100) throw new ArgumentException();
        return users;
    }

}

internal sealed class TelegramFailure(string code, int delaySeconds = 5, bool permanent = false) : Exception(code)
{
    public int DelaySeconds { get; } = delaySeconds;
    public bool Permanent { get; } = permanent;
}
