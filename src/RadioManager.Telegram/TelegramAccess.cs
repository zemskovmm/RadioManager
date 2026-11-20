using System.Text.Json;
using RadioManager.Backend;

namespace RadioManager.Telegram;

// Each authorization boundary reads current authority. The synchronous constructor
// retains the existing controlled-fixture seam without blocking on storage tasks.
internal sealed class TelegramAccess
{
    private readonly Func<CancellationToken, Task<IReadOnlyDictionary<long, string>>> read;

    internal TelegramAccess(ITeamAccessStore store) => read = async ct => (await store.ReadAsync(ct)).TelegramUsers;
    internal TelegramAccess(Func<IReadOnlyDictionary<long, string>> users) => read = _ => Task.FromResult(users());

    internal async Task<string?> UserAsync(long sender, CancellationToken ct)
    {
        var user = (await read(ct)).GetValueOrDefault(sender);
        return string.IsNullOrWhiteSpace(user) ? null : user;
    }
    internal async Task<bool> IsCurrentAsync(long sender, string user, CancellationToken ct) => await UserAsync(sender, ct) == user;

    internal static bool TrySender(JsonElement message, out long sender)
    {
        sender = 0;
        return message.ValueKind == JsonValueKind.Object && !message.TryGetProperty("sender_chat", out _) && message.TryGetProperty("from", out var from) &&
            from.ValueKind == JsonValueKind.Object && from.TryGetProperty("is_bot", out var bot) && bot.ValueKind == JsonValueKind.False &&
            from.TryGetProperty("id", out var identity) && identity.ValueKind == JsonValueKind.Number && identity.TryGetInt64(out sender) && sender > 0;
    }
}