using RadioManager.Backend;

namespace RadioManager.Telegram;

internal static class TelegramSubmission
{
    internal const string Accepted = "Submission accepted.";

    internal static string Ready(string? title, string folder, Guid topicId, Uri origin)
        => folder is "Inbox" or "Review"
            ? $"{TelegramNotifications.Format(title, folder)}\nOpen lead: {PresenterLinks.Topic(origin, topicId).AbsoluteUri}"
            : throw new ArgumentOutOfRangeException(nameof(folder));
}
