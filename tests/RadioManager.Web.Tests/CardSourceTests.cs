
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
        await Check(attribution, date, "en-GB", "11 November · Demon Smart");
        await Check("Анна Иванова", date, "ru-RU", "11 ноября · Анна Иванова");
        await Check(attribution, null, "ru-RU", "Дата неизвестна · Demon Smart");
        foreach (var source in new[] { "team@example.test", "12345", "Telegram sender", "telegram sender", "private chat", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", "Telegram sender team@example.test (id 123; internal user x)", "" })
            await Check(source, date, "en-GB", "11 November");
        await Check(attribution, date, "en-GB", attribution, inbox: false);
        Console.WriteLine("Inbox card source rendering passed (localized dates, legacy date, private metadata, non-Inbox source).");

        Task Check(string source, DateTime? newsDate, string culture, string expected, bool inbox = true) => renderer.Dispatcher.InvokeAsync(async () =>
        {
            var topic = new Topic(Guid.Empty, "", null, "", source, null, 1, new(SystemFolder.Inbox, null, null), []) { NewsDateUtc = newsDate };
            RenderFragment card = builder =>
            {
                builder.OpenComponent<CardSource>(0);
                builder.AddComponentParameter(1, nameof(CardSource.Item), topic);
                builder.AddComponentParameter(2, nameof(CardSource.Inbox), inbox);
                builder.CloseComponent();
            };
            var root = await renderer.RenderComponentAsync<CascadingValue<string>>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Name"] = "InboxLanguage", ["Value"] = culture, ["ChildContent"] = card
            }));
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            var wanted = inbox ? $"<small class=\"card-source\">{expected}</small>" : $"<small class=\"card-source\" title=\"{source}\">{expected}</small>";
            if (html != wanted) throw new InvalidOperationException($"Expected {wanted}; rendered {html}");
        });
    }
}