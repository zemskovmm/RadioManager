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
    using var api = new TelegramApi(settings.Token);
    var teamAccess = new SqlTeamAccessStore(settings.MySql, new([], new(settings.Approved)));
    try { await new TelegramIntake(settings, api, new TopicService(settings.MySql, store), code => Console.Error.WriteLine("Telegram intake: " + code),
        teamAccess: teamAccess).Run(stop.Token); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
}
catch
{
    Console.Error.WriteLine("Telegram intake failed. Check private configuration, deployed schema and service availability; details suppressed.");
    Environment.ExitCode = 1;
}
