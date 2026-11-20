using System.Runtime.InteropServices;
using RadioManager.Backend;
using RadioManager.Telegram;

try
{
    if (args.Length != 0) throw new ArgumentException();
    var settings = TelegramSettings.Read(Environment.GetEnvironmentVariable);
    var store = new ManagedAttachmentStore(settings.Attachments);
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.Cancel(); });
    string Need(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value ? value : throw new ArgumentException();
    var model = new PreparationModelOptions(new Uri(Need("RADIOMANAGER_MODEL_ENDPOINT")), Need("RADIOMANAGER_MODEL_KEY"), Need("RADIOMANAGER_MODEL_DEPLOYMENT"));
    using var classifier = new TelegramClassifier(model);
    using var queryInterpreter = new TelegramQueryInterpreter(model);
    bool Enabled(string name) => Environment.GetEnvironmentVariable(name) switch
    { null or "false" => false, "true" => true, _ => throw new ArgumentException() };
    var image = Enabled("RADIOMANAGER_IMAGE_ENABLED") ? new ImagePreparationOptions(new(new Uri(Need("RADIOMANAGER_IMAGE_ENDPOINT")), Need("RADIOMANAGER_IMAGE_KEY"), Need("RADIOMANAGER_IMAGE_DEPLOYMENT"))) : null;
    var voice = Enabled("RADIOMANAGER_VOICE_ENABLED") ? new VoicePreparationOptions(new Uri(Need("RADIOMANAGER_VOICE_ENDPOINT")), Need("RADIOMANAGER_VOICE_KEY"), Need("RADIOMANAGER_VOICE_MODEL"), Need("RADIOMANAGER_VOICE_FFMPEG")) : null;
    using var media = new SubmissionMedia(image, voice);
    using var vectors = VectorServices.OptionalFromEnvironment();
    using var api = new TelegramApi(settings.Token);
    var teamAccess = new SqlTeamAccessStore(settings.MySql, new([], new(settings.Approved)));
    try { await new TelegramIntake(settings, api, new TopicService(settings.MySql, store), code => Console.Error.WriteLine("Telegram intake: " + code),
        classifier: classifier, queryInterpreter: queryInterpreter, retrieval: vectors?.Retrieval(settings.MySql), mediaUnderstanding: media, teamAccess: teamAccess).Run(stop.Token); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
}
catch
{
    Console.Error.WriteLine("Telegram intake failed. Check private configuration, deployed schema and service availability; details suppressed.");
    Environment.ExitCode = 1;
}
