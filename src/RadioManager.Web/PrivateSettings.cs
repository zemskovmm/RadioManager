using System.Globalization;
using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;
using MySqlConnector;
using RadioManager.Backend;

namespace RadioManager.Web;

internal sealed record LocalStorageSettings(string Connection, string Attachments, string Keys);

internal sealed record PrivateSettings(string ClientId, string ClientSecret, string[] Emails,
    LocalStorageSettings? LocalStorage, Uri Origin, bool AzureStorage, IReadOnlyList<System.Net.IPNetwork> IngressNetworks)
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
        var origin = PresenterLinks.ReadOrigin(Required("RadioManager:PublicOrigin"))
            ?? throw new InvalidOperationException("PublicOrigin must be an HTTPS origin without path, query or credentials.");
        return new(id, secret, emails, local, origin, azureStorage, azureContainerApps
            ? CloudHosting.ReadIngressNetworks(configuration["RadioManager:AcaIngressPeer"]) : []);

        bool Mode(string name, string localValue, string cloudValue) => configuration[name] switch
        {
            null => false,
            var value when value == localValue => false,
            var value when value == cloudValue => true,
            _ => throw new InvalidOperationException("Invalid explicit hosting/storage mode: " + name)
        };
    }
    internal static bool ValidEmail(string? email) => email is { Length: > 0 and <= 254 }
        && !email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
        && MailAddress.TryCreate(email, out var parsed) && parsed.Address == email;

    internal static Dictionary<long, string> ReadTelegramSeed(string? json, bool optional)
    {
        if (optional && string.IsNullOrEmpty(json)) return [];
        try
        {
            if (json is null || json.Length > 32 * 1024) throw new FormatException();
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new FormatException();
            var users = new Dictionary<long, string>();
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                if (!long.TryParse(entry.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0
                    || entry.Value.ValueKind != JsonValueKind.String || entry.Value.GetString() is not { } name
                    || !Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9._@-]{0,127}\z", RegexOptions.CultureInvariant)
                    || !users.TryAdd(id, name)) throw new FormatException();
            }
            if (users.Count > 100 || (!optional && users.Count == 0)) throw new FormatException();
            return users;
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        { throw new InvalidOperationException("Configure explicit approved Telegram participants; details suppressed."); }
    }
}
