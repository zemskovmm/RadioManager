using System.Net.Mail;
using MySqlConnector;

namespace RadioManager.Web;

internal sealed record LocalStorageSettings(string Connection, string Attachments, string Keys);

internal sealed record PrivateSettings(string ClientId, string ClientSecret, string[] Emails,
    LocalStorageSettings? LocalStorage, Uri Origin, bool AzureStorage, bool AzureContainerApps)
{
    internal static PrivateSettings Read(IConfiguration configuration)
    {
        string Required(string name) => string.IsNullOrWhiteSpace(configuration[name])
            ? throw new InvalidOperationException("Missing private configuration: " + name) : configuration[name]!;
        var id = Required("Google:ClientId");
        var secret = Required("Google:ClientSecret");
        var emails = configuration.GetSection("Google:ApprovedEmails").Get<string[]>() ?? [];
        if (emails.Length == 0 || emails.Any(e => !ValidEmail(e))) throw new InvalidOperationException("Configure Google:ApprovedEmails as explicit email addresses.");
        var azureStorage = Mode("RadioManager:StorageMode", "MySql", "Azure");
        var azureContainerApps = Mode("RadioManager:HostingMode", "DirectTls", "AzureContainerApps");
        if (azureContainerApps && !azureStorage)
            throw new InvalidOperationException("AzureContainerApps hosting requires explicit Azure storage mode.");
        LocalStorageSettings? local = null;
        if (!azureStorage)
        {
            var connection = Required("RadioManager:MySql");
            _ = new MySqlConnectionStringBuilder(connection);
            var attachments = Required("RadioManager:Attachments");
            var keys = Required("RadioManager:DataProtectionKeys");
            if (!Path.IsPathFullyQualified(attachments) || !Path.IsPathFullyQualified(keys) || !Directory.Exists(keys)
                || (File.GetAttributes(keys) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Provision absolute private attachment and key directories.");
            local = new(connection, attachments, keys);
        }
        var origin = new Uri(Required("RadioManager:PublicOrigin"), UriKind.Absolute);
        if (origin.Scheme != "https" || origin.AbsolutePath != "/" || origin.UserInfo != "" || origin.Query != "" || origin.Fragment != "")
            throw new InvalidOperationException("PublicOrigin must be an HTTPS origin without path, query or credentials.");
        return new(id, secret, emails, local, origin, azureStorage, azureContainerApps);

        bool Mode(string name, string localValue, string cloudValue) => configuration[name] switch
        {
            null => false,
            var value when value == localValue => false,
            var value when value == cloudValue => true,
            _ => throw new InvalidOperationException("Invalid explicit hosting/storage mode: " + name)
        };
    }
    internal bool Approves(string? email) => email is not null && ValidEmail(email) && Emails.Contains(email, StringComparer.OrdinalIgnoreCase);
    private static bool ValidEmail(string? email) => email is not null && MailAddress.TryCreate(email, out var parsed) && parsed.Address == email && !email.Any(char.IsWhiteSpace);
}
