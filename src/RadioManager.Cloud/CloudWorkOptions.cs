using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using RadioManager.Backend;
using RadioManager.Telegram;
using RadioManager.Worker;

namespace RadioManager.Cloud;

// Private values never become diagnostics or the output of ToString(). Parsing constructs no clients.
public sealed class CloudWorkOptions
{
    public required PreparationModelOptions Model { get; init; }
    public required CloudTelegramOptions Telegram { get; init; }
    internal TeamAccess? TelegramSeed { get; init; }
    public PreparationModelOptions? ClassifierModel { get; init; }
    public PreparationModelOptions? QueryModel { get; init; }
    public PreparationModelOptions? ResearchModel { get; init; }
    public ImagePreparationOptions? Images { get; init; }
    public VoicePreparationOptions? Speech { get; init; }
    public CloudVectorConfiguration? Embeddings { get; init; }
    public DispatchOptions Dispatch { get; init; } = new() { BatchSize = 1, Concurrency = 1 };
    public TextPreparationOptions Preparation { get; init; } = new();
    public override string ToString() => "Private cloud worker configuration";

    public static CloudWorkOptions Read(Func<string, string?> read)
    {
        string Need(string name) => read(name) is { Length: > 0 } text && !text.Any(char.IsControl) ? text : throw new ArgumentException("CloudConfigurationInvalid");
        bool Flag(string name, bool fallback = false) => read(name) switch { null => fallback, "true" => true, "false" => false, _ => throw new ArgumentException("CloudConfigurationInvalid") };
        int Number(string name, int fallback) => read(name) is { } text ? int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture) : fallback;
        Uri Endpoint(string name)
        {
            var uri = new Uri(Need(name), UriKind.Absolute);
            if (uri.Scheme != "https" || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.AbsoluteUri.Length > 2048)
                throw new ArgumentException("CloudConfigurationInvalid");
            return uri;
        }
        PreparationModelOptions Model(string prefix) => new(Endpoint(prefix + "_ENDPOINT"), Need(prefix + "_KEY"), Need(prefix + "_DEPLOYMENT"));
        PreparationModelOptions? Override(string prefix) => new[] { "_ENDPOINT", "_KEY", "_DEPLOYMENT" }.Any(s => read(prefix + s) is not null) ? Model(prefix) : null;
        var main = Model("RADIOMANAGER_MODEL");
        var token = Need("RADIOMANAGER_TELEGRAM_TOKEN");
        if (!Regex.IsMatch(token, @"^[1-9][0-9]{0,15}:[A-Za-z0-9_-]{20,128}$", RegexOptions.CultureInvariant)) throw new ArgumentException("CloudConfigurationInvalid");
        var bot = long.Parse(token.Split(':')[0], CultureInfo.InvariantCulture);
        var username = Need("RADIOMANAGER_TELEGRAM_USERNAME");
        if (!Regex.IsMatch(username, "^[A-Za-z][A-Za-z0-9_]{4,31}$", RegexOptions.CultureInvariant)) throw new ArgumentException("CloudConfigurationInvalid");
        using var doc = JsonDocument.Parse(Need("RADIOMANAGER_TELEGRAM_USERS"));
        var users = new Dictionary<long, string>();
        foreach (var item in doc.RootElement.EnumerateObject())
        {
            if (!long.TryParse(item.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0
                || item.Value.ValueKind != JsonValueKind.String || item.Value.GetString() is not { } name
                || !Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9._@-]{0,127}$", RegexOptions.CultureInvariant) || !users.TryAdd(id, name))
                throw new ArgumentException("CloudConfigurationInvalid");
        }
        if (users.Count is < 1 or > 100) throw new ArgumentException("CloudConfigurationInvalid");
        var dispatch = new DispatchOptions { BatchSize = Number("RADIOMANAGER_BATCH_SIZE", 1), Concurrency = Number("RADIOMANAGER_CONCURRENCY", 1) };
        dispatch.Validate();
        var embeddings = CloudVectorServices.ReadConfiguration(read);
        return new()
        {
            Model = main, Telegram = new(bot, username, token, () => users), TelegramSeed = new([], users),
            ClassifierModel = Override("RADIOMANAGER_CLASSIFIER"), QueryModel = Override("RADIOMANAGER_QUERY"),
            ResearchModel = Flag("RADIOMANAGER_RESEARCH_ENABLED", true) ? Override("RADIOMANAGER_RESEARCH") ?? main : null,
            Images = Flag("RADIOMANAGER_IMAGE_ENABLED") ? new(Model("RADIOMANAGER_IMAGE")) : null,
            Speech = Flag("RADIOMANAGER_VOICE_ENABLED") ? new(Endpoint("RADIOMANAGER_VOICE_ENDPOINT"), Need("RADIOMANAGER_VOICE_KEY"),
                Need("RADIOMANAGER_VOICE_MODEL"), Need("RADIOMANAGER_VOICE_FFMPEG")) : null,
            Embeddings = embeddings, Dispatch = dispatch,
            // The Storage server fencing envelope requires headroom; do not expose a shorter processing lease.
            Preparation = new() { Lease = TimeSpan.FromSeconds(120), ModelTimeout = TimeSpan.FromSeconds(Number("RADIOMANAGER_MODEL_TIMEOUT_SECONDS", 45)),
                MaximumModelAttempts = Number("RADIOMANAGER_MODEL_ATTEMPTS", 2), MaximumProcessingFailures = Number("RADIOMANAGER_PROCESSING_FAILURES", 3),
                RetryDelay = TimeSpan.FromSeconds(Number("RADIOMANAGER_RETRY_SECONDS", 30)) }
        };
    }
}


public static class CloudJobBudget
{
    // Pass the IaC replicaTimeout as RADIOMANAGER_JOB_TIMEOUT_SECONDS when changing either default.
    public static TimeSpan Read(string command, Func<string, string?> read)
    {
        var maximum = command == "work" ? 1800 : 240;
        var seconds = read("RADIOMANAGER_JOB_TIMEOUT_SECONDS") is { } text
            ? int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture) : command == "work" ? 900 : 240;
        if (seconds < 30 || seconds > maximum) throw new ArgumentException("CloudConfigurationInvalid");
        return TimeSpan.FromSeconds(seconds - 15);
    }
}
