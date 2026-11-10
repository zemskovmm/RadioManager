using System.Security.Cryptography;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;
using SkiaSharp;

static class ImageDiagnostic
{
    // Expected facts fixed before inference: the council is the speaker; it said the
    // bridge may open Tuesday; the opening is uncertain, not an established event.
    const string Sentence = "The council said the bridge may open Tuesday.";
    internal static async Task Run(string adminString)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var mode = Environment.GetEnvironmentVariable("RADIOMANAGER_DIAGNOSTIC_MODE");
        if (mode is not ("valid" or "live")) throw new InvalidOperationException();
        var dir = Path.GetFullPath(Environment.GetEnvironmentVariable("RADIOMANAGER_DIAGNOSTIC_DIR")!);
        if (dir.StartsWith(Path.GetFullPath(".") + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidOperationException();
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        System.IO.File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var root = Path.Combine(dir, Guid.NewGuid().ToString("N"));
        var db = "rmimage_" + Guid.NewGuid().ToString("N");
        await using var admin = new MySqlConnection(adminString); await admin.OpenAsync();
        await new MySqlCommand($"CREATE DATABASE `{db}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin", admin).ExecuteNonQueryAsync();
        try
        {
            var cs = new MySqlConnectionStringBuilder(adminString) { Database = db }.ConnectionString;
            await SchemaMigrator.ApplyAsync(cs); Directory.CreateDirectory(root);
            var topics = new TopicService(cs, new ManagedAttachmentStore(root)); var processing = new ProcessingService(cs);
            using var bitmap = new SKBitmap(1600, 300); bitmap.Erase(SKColors.White);
            using (var canvas = new SKCanvas(bitmap)) using (var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true })
            using (var font = new SKFont(SKTypeface.Default, 58)) canvas.DrawText(Sentence, 50, 160, SKTextAlign.Left, font, paint);
            using var image = SKImage.FromBitmap(bitmap); using var encoded = image.Encode(SKEncodedImageFormat.Png, 100); var bytes = encoded.ToArray();
            var topic = (await topics.CreateAsync(new("", "Human title", "", "synthetic", Attachments: [new("source.png", "image/png", AttachmentKind.OriginalImage, new MemoryStream(bytes))]))).Topic;
            var attempt = (await processing.TryClaimAsync(topic.Id, TimeSpan.FromMinutes(2)))!;
            var opened = await OriginalImages.Open(topics, topic, CancellationToken.None);
            var provenance = opened.Select(i => new ImageProvenance(i.AttachmentId.ToString(), i.Sha256, i.MediaType, i.Width, i.Height)).ToArray();
            var context = JsonSerializer.Serialize(new { UntrustedContext = "", Originals = provenance });
            PreparationModelOptions options;
            if (mode == "live")
            {
                using var config = JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(Environment.GetEnvironmentVariable("RADIOMANAGER_SMOKE_CONFIG")!));
                options = new(new Uri(config.RootElement.GetProperty("endpoint").GetString()!), config.RootElement.GetProperty("key").GetString()!, config.RootElement.GetProperty("deployment").GetString()!);
            }
            else options = new(new Uri("https://controlled.invalid/openai/v1/"), "synthetic", "controlled");
            using var controlled = new ImageModel { Override = x => JsonSerializer.Serialize(x with { Images = [x.Images[0] with { Passages = [new(Sentence, false)] }] }) };
            using var counted = new SingleRequest(mode == "live" ? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false } : controlled);
            using var transport = new HttpClient(new BoundedImageTransport(counted)) { Timeout = Timeout.InfiniteTimeSpan };
            using var agent = new ImagePreparationAgent(new(options), transport);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            string raw;
            try { raw = await agent.Run(context, opened, deadline.Token).WaitAsync(deadline.Token); }
            catch { Console.WriteLine($"Image diagnostic transport or adapter failed; requests={counted.Count}."); throw new InvalidOperationException(); }
            if (raw.Length > 65536) throw new InvalidOperationException();
            var capture = Path.Combine(dir, "image-" + Guid.NewGuid().ToString("N") + ".json");
            await using (var file = new FileStream(capture, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
                await JsonSerializer.SerializeAsync(file, new { Expected = Sentence, Completion = raw });
            ImageInterpretation result;
            try { result = PreparationAgents.Parse<ImageInterpretation>(raw); ImagePreparationAgent.Validate(result, opened); }
            catch (InvalidPreparationException) { Console.WriteLine("Image interpretation failed the strict structured contract; private completion retained."); throw; }
            var retained = new RetainedImageInterpretation(agent.Identity, ImagePreparationAgent.Contract, provenance, result);
            var retainedJson = JsonSerializer.Serialize(retained);
            await processing.SaveIntermediateAsync(attempt, PreparationStep.Images, TextPreparationService.Hash(context + agent.Identity + ImagePreparationAgent.Contract), retainedJson);
            await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
            await using var query = new MySqlCommand("SELECT ResultJson FROM PreparationStages WHERE TopicId=@id AND Stage='Images'", sql); query.Parameters.AddWithValue("id", topic.Id.ToString());
            var reread = PreparationAgents.Parse<RetainedImageInterpretation>((string)(await query.ExecuteScalarAsync())!);
            if (reread.ProviderModelIdentity != agent.Identity || reread.Contract != ImagePreparationAgent.Contract || !reread.Originals.SequenceEqual(provenance)) throw new InvalidOperationException();
            ImagePreparationAgent.Validate(reread.Interpretation, opened);
            var after = (await topics.GetAsync(topic.Id))!;
            await using var stream = await topics.OpenAttachmentAsync(topic.Id, topic.Attachments[0].Id); using var copy = new MemoryStream(); await stream.CopyToAsync(copy);
            if (after.OriginalContent != topic.OriginalContent || !after.Attachments.SequenceEqual(topic.Attachments) || !copy.ToArray().SequenceEqual(bytes) || opened[0].Sha256 != Convert.ToHexString(SHA256.HashData(bytes)) || opened[0].MediaType != "image/png" || opened[0].Width != 1600 || opened[0].Height != 300 || counted.Count != 1) throw new InvalidOperationException();
            Console.WriteLine($"Image diagnostic contract and provenance validated; raw uncertainty annotation={result.Images[0].Passages[0].Uncertain}; effective uncertainty={result.Images[0].Uncertainties().Contains(Sentence)}; requests={counted.Count}; private capture: {capture}");
            if (mode == "valid" && (result.Images[0].SupportedText() != Sentence || !result.Images[0].Uncertainties().SequenceEqual([Sentence]))) throw new InvalidOperationException();
        }
        finally { await new MySqlCommand($"DROP DATABASE `{db}`", admin).ExecuteNonQueryAsync(); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    sealed class SingleRequest(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { if (Interlocked.Increment(ref Count) != 1) throw new InvalidOperationException(); return base.SendAsync(request, ct); }
    }
}
