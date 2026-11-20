using System.Globalization;
using System.Net.Mail;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RadioManager.Backend;

public interface ITeamAccessStore
{
    Task<TeamAccess> ReadAsync(CancellationToken ct = default);
    Task ChangeAsync(string actorEmail, string channel, string identifier, string? internalName, bool grant, CancellationToken ct = default);
}

public record TeamAccess(string[] Emails, Dictionary<long, string> TelegramUsers)
{
    public bool Approves(string? email) => TeamAccessPolicy.ValidEmail(email) && Emails.Contains(email!, StringComparer.OrdinalIgnoreCase);
}

// Only explicit decisions are stored. A negative decision must survive even if the
// caller has no seed for that channel, or the identity is removed from configuration.
internal sealed record TeamAccessDeltas(
    [property: JsonRequired] Dictionary<string, bool> Web,
    [property: JsonRequired] Dictionary<long, string?> Telegram)
{
    public static TeamAccessDeltas Empty() => new(new(StringComparer.OrdinalIgnoreCase), []);
}

internal readonly record struct TeamAccessEdit(string? Email, long TelegramId, string? InternalName, bool Grant);

internal static partial class TeamAccessPolicy
{
    private const int MaxDecisionsPerChannel = 4096;
    private static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    internal static bool ValidEmail(string? value) => value is { Length: > 0 and <= 254 }
        && !value.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch))
        && MailAddress.TryCreate(value, out var address) && address.Address == value;

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._@-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex InternalNamePattern();

    private static bool ValidName(string? value) => value is { Length: > 0 and <= 128 } && InternalNamePattern().IsMatch(value);

    internal static TeamAccess CopySeed(TeamAccess seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        if (seed.Emails.Any(e => !ValidEmail(e)) || seed.TelegramUsers.Any(x => x.Key <= 0 || !ValidName(x.Value)))
            throw new ArgumentException("Invalid configured team access.", nameof(seed));
        return new(seed.Emails.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), new(seed.TelegramUsers));
    }

    internal static TeamAccessEdit Parse(string channel, string identifier, string? internalName, bool grant)
    {
        if (channel == "web")
        {
            if (!ValidEmail(identifier)) throw new ArgumentException("Enter a valid email address.", nameof(identifier));
            if (internalName is not null) throw new ArgumentException("Web access does not use an internal name.", nameof(internalName));
            return new(identifier, 0, null, grant);
        }
        if (channel != "telegram") throw new ArgumentException("Invalid team access channel.", nameof(channel));
        if (identifier is not { Length: > 0 and <= 19 } ||
            !long.TryParse(identifier, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 ||
            identifier != id.ToString(CultureInfo.InvariantCulture))
            throw new ArgumentException("Enter a positive numeric Telegram user ID.", nameof(identifier));
        if ((grant || internalName is not null) && !ValidName(internalName))
            throw new ArgumentException("Enter a valid Telegram internal name (up to 128 letters, digits or ._@-).", nameof(internalName));
        return new(null, id, grant ? internalName : null, grant);
    }

    internal static TeamAccess Merge(TeamAccess seed, TeamAccessDeltas deltas)
    {
        var emails = new HashSet<string>(seed.Emails, StringComparer.OrdinalIgnoreCase);
        var telegram = new Dictionary<long, string>(seed.TelegramUsers);
        foreach (var (email, grant) in deltas.Web)
            if (grant) emails.Add(email); else emails.Remove(email);
        foreach (var (id, name) in deltas.Telegram)
            if (name is null) telegram.Remove(id); else telegram[id] = name;
        return new(emails.Order(StringComparer.OrdinalIgnoreCase).ToArray(), telegram);
    }

    internal static bool Change(TeamAccess seed, TeamAccessDeltas deltas, string actorEmail, TeamAccessEdit edit)
    {
        var current = Merge(seed, deltas);
        if (!current.Approves(actorEmail)) throw new UnauthorizedAccessException("Current web access is required to manage the team.");
        if (edit.Email is { } email)
        {
            if (!edit.Grant && current.Emails.Length == 1 && current.Approves(email))
                throw new InvalidOperationException("At least one web member must retain access.");
            if (deltas.Web.TryGetValue(email, out var prior) && prior == edit.Grant) return false;
            if (!deltas.Web.ContainsKey(email) && deltas.Web.Count >= MaxDecisionsPerChannel)
                throw new InvalidOperationException("The web access decision limit has been reached.");
            deltas.Web[email] = edit.Grant;
        }
        else
        {
            if (edit.Grant && current.TelegramUsers.TryGetValue(edit.TelegramId, out var name) && name != edit.InternalName)
                throw new InvalidOperationException("This Telegram user ID already has a different internal name. Revoke it before granting it again.");
            if (deltas.Telegram.TryGetValue(edit.TelegramId, out var prior) && prior == edit.InternalName) return false;
            if (!deltas.Telegram.ContainsKey(edit.TelegramId) && deltas.Telegram.Count >= MaxDecisionsPerChannel)
                throw new InvalidOperationException("The Telegram access decision limit has been reached.");
            deltas.Telegram[edit.TelegramId] = edit.InternalName;
        }
        return true;
    }

    internal static string Encode(TeamAccessDeltas deltas) => JsonSerializer.Serialize(deltas, Json);

    internal static TeamAccessDeltas Decode(string json)
    {
        try
        {
            var value = JsonSerializer.Deserialize<TeamAccessDeltas>(json, Json);
            var result = TeamAccessDeltas.Empty();
            if (value?.Web is null || value.Telegram is null || value.Web.Count > MaxDecisionsPerChannel || value.Telegram.Count > MaxDecisionsPerChannel)
                throw new InvalidDataException("Invalid stored team access.");
            foreach (var (email, grant) in value.Web)
                if (!ValidEmail(email) || !result.Web.TryAdd(email, grant)) throw new InvalidDataException("Invalid stored web access.");
            foreach (var (id, name) in value.Telegram)
                if (id <= 0 || (name is not null && !ValidName(name))) throw new InvalidDataException("Invalid stored Telegram access.");
            return result with { Telegram = value.Telegram };
        }
        catch (JsonException) { throw new InvalidDataException("Invalid stored team access."); }
    }
}
