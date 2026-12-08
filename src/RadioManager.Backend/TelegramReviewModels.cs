namespace RadioManager.Backend;

public sealed record TelegramReviewAction(long BotId, string QueryId, long SenderId, long MessageBotId,
    long ChatId, long MessageId, string Token, bool Accept);
public sealed record TelegramReviewResult(string Outcome, Guid? TopicId = null, bool ClearControls = false);
