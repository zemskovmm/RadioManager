using System.Net.Mail;
using MySqlConnector;

namespace RadioManager.Web;

internal sealed record PrivateSettings(string ClientId, string ClientSecret, string[] Emails,
    string Connection, string Attachments, string Keys, Uri Origin)
{
    internal static PrivateSettings Read(IConfiguration configuration)
    {
        string Required(string name) => string.IsNullOrWhiteSpace(configuration[name])
            ? throw new InvalidOperationException("Missing private configuration: " + name) : configuration[name]!;
        var id = Required("Google:ClientId");
        var secret = Required("Google:ClientSecret");
        var emails = configuration.GetSection("Google:ApprovedEmails").Get<string[]>() ?? [];
        if (emails.Length == 0 || emails.Any(e => !ValidEmail(e))) throw new InvalidOperationException("Configure Google:ApprovedEmails as explicit email addresses.");
        var connection = Required("RadioManager:MySql");
        _ = new MySqlConnectionStringBuilder(connection);
        var attachments = Required("RadioManager:Attachments");
        var keys = Required("RadioManager:DataProtectionKeys");
        if (!Path.IsPathFullyQualified(attachments) || !Path.IsPathFullyQualified(keys) || !Directory.Exists(keys)
            || (File.GetAttributes(keys) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Provision absolute private attachment and key directories.");
        var origin = new Uri(Required("RadioManager:PublicOrigin"), UriKind.Absolute);
        if (origin.Scheme != "https" || origin.AbsolutePath != "/" || origin.UserInfo != "" || origin.Query != "" || origin.Fragment != "")
            throw new InvalidOperationException("PublicOrigin must be an HTTPS origin without path, query or credentials.");
        return new(id, secret, emails, connection, attachments, keys, origin);
    }
    internal bool Approves(string? email) => email is not null && ValidEmail(email) && Emails.Contains(email, StringComparer.OrdinalIgnoreCase);
    private static bool ValidEmail(string? email) => email is not null && MailAddress.TryCreate(email, out var parsed) && parsed.Address == email && !email.Any(char.IsWhiteSpace);
}
