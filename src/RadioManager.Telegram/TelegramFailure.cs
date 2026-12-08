namespace RadioManager.Telegram;

internal sealed class TelegramFailure(string code, int delaySeconds = 5, bool permanent = false) : Exception(code)
{
    public int DelaySeconds { get; } = delaySeconds;
    public bool Permanent { get; } = permanent;
}
