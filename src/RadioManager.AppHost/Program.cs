using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// The AppHost consumes private environment settings and never prints their values.
try
{
    string Need(string name) => Environment.GetEnvironmentVariable("RM_HOST_" + name) is { } value && !string.IsNullOrWhiteSpace(value)
        ? value : throw new InvalidOperationException("Missing required AppHost setting: RM_HOST_" + name);
    bool Enabled(string name) => Environment.GetEnvironmentVariable("RM_HOST_" + name) switch
    {
        null or "false" => false,
        "true" => true,
        _ => throw new InvalidOperationException("RM_HOST_" + name + " must be true or false.")
    };
    var workerEnabled = Enabled("WORKER_ENABLED");
    var telegramEnabled = Enabled("TELEGRAM_ENABLED");
    var vectorEnabled = Enabled("VECTOR_ENABLED");
    var telegramImages = telegramEnabled && Enabled("TELEGRAM_IMAGE_ENABLED");
    var telegramVoice = telegramEnabled && Enabled("TELEGRAM_VOICE_ENABLED");
    var imageEnabled = workerEnabled && Enabled("IMAGE_ENABLED");
    var imageEndpoint = (imageEnabled || telegramImages) ? Need("IMAGE_ENDPOINT") : null;
    var imageKey = (imageEnabled || telegramImages) ? Need("IMAGE_KEY") : null;
    var imageDeployment = (imageEnabled || telegramImages) ? Need("IMAGE_DEPLOYMENT") : null;
    var voiceEnabled = workerEnabled && Enabled("VOICE_ENABLED");
    var voiceSettings = new[] { "ENDPOINT", "KEY", "MODEL", "FFMPEG" }.ToDictionary(key => key, key => (voiceEnabled || telegramVoice) ? Need("VOICE_" + key) : null);
    // Capture optional settings before removing private inputs from inherited environment.
    var workerSettings = new[] { "BATCH_SIZE", "CONCURRENCY", "DISPATCH_SECONDS" }
        .ToDictionary(key => key, key => Environment.GetEnvironmentVariable("RM_HOST_" + key));
    var vectorSettings = new[] { "INDEX", "QDRANT", "OLLAMA", "MODEL", "DIGEST", "DIMENSIONS", "CHUNK_CHARACTERS", "OVERLAP_CHARACTERS", "MAXIMUM_MATERIAL_CHARACTERS", "BATCH_SIZE" }
        .ToDictionary(key => key, key => Environment.GetEnvironmentVariable("RM_HOST_VECTOR_" + key));
    var mysql = Need("MYSQL");
    var attachments = Need("ATTACHMENTS");
    var keys = Need("DATA_PROTECTION_KEYS");
    if (!Path.IsPathFullyQualified(attachments) || !Directory.Exists(attachments))
        throw new InvalidOperationException("RM_HOST_ATTACHMENTS must be an existing absolute directory.");
    if (!Path.IsPathFullyQualified(keys) || !Directory.Exists(keys))
        throw new InvalidOperationException("RM_HOST_DATA_PROTECTION_KEYS must be an existing absolute directory.");
    var clientId = Need("GOOGLE_CLIENT_ID");
    var clientSecret = Need("GOOGLE_CLIENT_SECRET");
    var emails = Need("GOOGLE_APPROVED_EMAILS").Split(',', StringSplitOptions.TrimEntries);
    if (emails.Any(string.IsNullOrWhiteSpace)) throw new InvalidOperationException("RM_HOST_GOOGLE_APPROVED_EMAILS must be a comma-separated list.");
    var origin = Need("PUBLIC_ORIGIN");
    var webUrl = Need("WEB_URL");
    var certificate = Need("TLS_CERTIFICATE_PATH");
    var certificatePassword = Environment.GetEnvironmentVariable("RM_HOST_TLS_CERTIFICATE_PASSWORD");
    var endpoint = (workerEnabled || telegramEnabled) ? Need("MODEL_ENDPOINT") : null;
    var modelKey = (workerEnabled || telegramEnabled) ? Need("MODEL_KEY") : null;
    var deployment = (workerEnabled || telegramEnabled) ? Need("MODEL_DEPLOYMENT") : null;
    var token = telegramEnabled ? Need("TELEGRAM_TOKEN") : null;
    var users = telegramEnabled ? Need("TELEGRAM_USERS") : Environment.GetEnvironmentVariable("RM_HOST_TELEGRAM_USERS");

    // Project processes inherit the AppHost environment. Remove private input and
    // direct component settings before Aspire starts, then map only what each needs.
    foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
    {
        var name = (string)entry.Key;
        if (name.StartsWith("RM_HOST_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("RADIOMANAGER_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("RadioManager__", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Google__", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase))
            Environment.SetEnvironmentVariable(name, null);
    }
    var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = args, DisableDashboard = true });
    var web = builder.AddProject<Projects.RadioManager_Web>("web", launchProfileName: null)
        .WithEnvironment("Google__ClientId", clientId).WithEnvironment("Google__ClientSecret", clientSecret)
        .WithEnvironment("RadioManager__MySql", mysql).WithEnvironment("RadioManager__Attachments", attachments)
        .WithEnvironment("RadioManager__DataProtectionKeys", keys).WithEnvironment("RadioManager__PublicOrigin", origin)
        .WithEnvironment("ASPNETCORE_URLS", webUrl).WithEnvironment("ASPNETCORE_Kestrel__Certificates__Default__Path", certificate);
    foreach (var setting in vectorSettings.Where(pair => !string.IsNullOrEmpty(pair.Value)))
        web.WithEnvironment("RADIOMANAGER_VECTOR_" + setting.Key, setting.Value!);
    if (!string.IsNullOrEmpty(certificatePassword)) web.WithEnvironment("ASPNETCORE_Kestrel__Certificates__Default__Password", certificatePassword);
    if (!string.IsNullOrWhiteSpace(users)) web.WithEnvironment("RADIOMANAGER_TELEGRAM_USERS", users);
    for (var i = 0; i < emails.Length; i++) web.WithEnvironment("Google__ApprovedEmails__" + i, emails[i]);
    if (workerEnabled)
    {
        var worker = builder.AddProject<Projects.RadioManager_Worker>("worker", launchProfileName: null)
            .WithEnvironment("RADIOMANAGER_MYSQL", mysql).WithEnvironment("RADIOMANAGER_ATTACHMENTS", attachments)
            .WithEnvironment("RADIOMANAGER_MODEL_ENDPOINT", endpoint!).WithEnvironment("RADIOMANAGER_MODEL_KEY", modelKey!)
            .WithEnvironment("RADIOMANAGER_MODEL_DEPLOYMENT", deployment!);
        if (voiceEnabled)
        {
            worker.WithEnvironment("RADIOMANAGER_VOICE_ENABLED", "true");
            foreach (var setting in voiceSettings) worker.WithEnvironment("RADIOMANAGER_VOICE_" + setting.Key, setting.Value!);
        }
        if (imageEnabled) worker.WithEnvironment("RADIOMANAGER_IMAGE_ENABLED", "true")
            .WithEnvironment("RADIOMANAGER_IMAGE_ENDPOINT", imageEndpoint!).WithEnvironment("RADIOMANAGER_IMAGE_KEY", imageKey!)
            .WithEnvironment("RADIOMANAGER_IMAGE_DEPLOYMENT", imageDeployment!);
        foreach (var setting in vectorSettings.Where(pair => !string.IsNullOrEmpty(pair.Value)))
            worker.WithEnvironment("RADIOMANAGER_VECTOR_" + setting.Key, setting.Value!);
        foreach (var setting in workerSettings.Where(pair => !string.IsNullOrEmpty(pair.Value)))
            worker.WithEnvironment("RADIOMANAGER_" + setting.Key, setting.Value!);
    }
    if (vectorEnabled)
    {
        var vector = builder.AddProject<Projects.RadioManager_Worker>("vectors", launchProfileName: null)
            .WithArgs("--vector-maintain").WithEnvironment("RADIOMANAGER_MYSQL", mysql);
        foreach (var setting in vectorSettings.Where(pair => !string.IsNullOrEmpty(pair.Value)))
            vector.WithEnvironment("RADIOMANAGER_VECTOR_" + setting.Key, setting.Value!);
    }
    if (telegramEnabled)
    {
        var telegram = builder.AddProject<Projects.RadioManager_Telegram>("telegram", launchProfileName: null)
            .WithEnvironment("RADIOMANAGER_MYSQL", mysql).WithEnvironment("RADIOMANAGER_ATTACHMENTS", attachments)
            .WithEnvironment("RADIOMANAGER_MODEL_ENDPOINT", endpoint!).WithEnvironment("RADIOMANAGER_MODEL_KEY", modelKey!)
            .WithEnvironment("RADIOMANAGER_MODEL_DEPLOYMENT", deployment!)
            .WithEnvironment("RADIOMANAGER_TELEGRAM_TOKEN", token!).WithEnvironment("RADIOMANAGER_TELEGRAM_USERS", users!);
        if (telegramImages) telegram.WithEnvironment("RADIOMANAGER_IMAGE_ENABLED", "true")
            .WithEnvironment("RADIOMANAGER_IMAGE_ENDPOINT", imageEndpoint!).WithEnvironment("RADIOMANAGER_IMAGE_KEY", imageKey!)
            .WithEnvironment("RADIOMANAGER_IMAGE_DEPLOYMENT", imageDeployment!);
        if (telegramVoice)
        {
            telegram.WithEnvironment("RADIOMANAGER_VOICE_ENABLED", "true");
            foreach (var setting in voiceSettings) telegram.WithEnvironment("RADIOMANAGER_VOICE_" + setting.Key, setting.Value!);
        }
        foreach (var setting in vectorSettings.Where(pair => !string.IsNullOrEmpty(pair.Value)))
            telegram.WithEnvironment("RADIOMANAGER_VECTOR_" + setting.Key, setting.Value!);
    }
    Console.WriteLine($"AppHost: web enabled; worker {(workerEnabled ? "enabled" : "disabled")}; telegram {(telegramEnabled ? "enabled" : "disabled")}; dashboard disabled.");
    var app = builder.Build();
    var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
    var notifications = app.Services.GetRequiredService<ResourceNotificationService>();
    _ = Task.Run(async () =>
    {
        var previous = new Dictionary<string, string>();
        try
        {
            await foreach (var change in notifications.WatchAsync(lifetime.ApplicationStopping))
            {
                var name = change.Resource.Name;
                if (name is not ("web" or "worker" or "telegram" or "vectors")) continue;
                var state = change.Snapshot.State?.Text;
                if (string.IsNullOrEmpty(state) || previous.GetValueOrDefault(change.ResourceId) == state) continue;
                previous[change.ResourceId] = state;
                Console.WriteLine($"Resource {name}: {state}");
            }
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested) { }
    });
    await app.RunAsync();
}
catch (InvalidOperationException error) when (error.Message.StartsWith("Missing required AppHost setting:", StringComparison.Ordinal) || error.Message.StartsWith("RM_HOST_", StringComparison.Ordinal))
{
    Console.Error.WriteLine(error.Message);
    Environment.ExitCode = 1;
}
catch (Exception)
{
    Console.Error.WriteLine("AppHost failed. Check private configuration and application logs; details suppressed.");
    Environment.ExitCode = 1;
}
