
using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RadioManager.Backend;
using RadioManager.Web.Components;

internal static class CardSourceTests
{
    public static async Task RunAsync()
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        const string attribution = "Telegram sender Demon Smart (id 123; internal user team@example.test); private chat  (id 456); message 789";
        var date = new DateTime(2026, 11, 11, 0, 0, 0, DateTimeKind.Utc);
        await Check("night-desk", date, "en-GB", "11 November");
        await Check(attribution, date, "en-GB", "11 November"); // Shaped like Telegram, but not a proven display name.
        await Check(attribution, date, "en-GB", "11 November · Demon Smart", displayName: "Demon Smart");
        await Check("private desk", date, "ru-RU", "11 ноября · Анна Иванова", displayName: "Анна Иванова");
        await Check(attribution, null, "ru-RU", "Дата неизвестна · Demon Smart", displayName: "Demon Smart");
        foreach (var unsafeName in new[] {
            "team@example.test", "@handle", "12345", "Telegram sender", "telegram sender", "private chat",
            "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", attribution, "", "J.Smith", "example.test", "Anne St.John", "Anne.J.",
            "J.. Smith", "J. example.test", "J. smith@example.test", "J. @handle", "J. Telegram sender",
            "Anne-J.", "example.test J.", "team@example.test J.", "@handle J.", "Telegram sender J." })
            await Check(attribution, date, "en-GB", "11 November", displayName: unsafeName);
        foreach (var name in new[] { "J. Smith", "Anne St. John", "Anne J.", "J. R." })
            await Check(attribution, date, "en-GB", $"11 November · {name}", displayName: name);
        foreach (var folder in Enum.GetValues<SystemFolder>())
            await Check(attribution, date, "en-GB", "11 November · Demon Smart", folder: folder, displayName: "Demon Smart");
        await Check(attribution, date, "en-GB", attribution, folder: null);
        Console.WriteLine("Card bylines passed in every workspace folder (localized dates, safe names, missing data); episode source preserved.");

        Task Check(string source, DateTime? newsDate, string culture, string expected, SystemFolder? folder = SystemFolder.Inbox, string? displayName = null) => renderer.Dispatcher.InvokeAsync(async () =>
        {
            var topic = new Topic(Guid.Empty, "", null, "", source, null, 1, new(folder, folder is null ? Guid.NewGuid() : null, null), [])
                { NewsDateUtc = newsDate, SenderDisplayName = displayName };
            RenderFragment card = builder =>
            {
                builder.OpenComponent<CardSource>(0);
                builder.AddComponentParameter(1, nameof(CardSource.Item), topic);
                builder.CloseComponent();
            };
            var root = await renderer.RenderComponentAsync<CascadingValue<string>>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Name"] = "InboxLanguage", ["Value"] = culture, ["ChildContent"] = card
            }));
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            var wanted = folder.HasValue ? $"<small class=\"card-source\">{expected}</small>" : $"<small class=\"card-source\" title=\"{source}\">{expected}</small>";
            if (html != wanted) throw new InvalidOperationException($"Expected {wanted}; rendered {html}");
        });
    }
}