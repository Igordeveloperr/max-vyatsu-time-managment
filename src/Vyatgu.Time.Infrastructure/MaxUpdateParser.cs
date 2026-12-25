using System.Text.Json;

namespace Vyatgu.Time.Infrastructure;

public sealed record IncomingMaxMessage(long UserId, string Text, string EventId);

public static class MaxUpdateParser
{
    public static IncomingMaxMessage? Parse(JsonElement update, out string reason)
    {
        reason = "unsupported_event";
        if (!update.TryGetProperty("update_type", out var type)) { reason = "missing_update_type"; return null; }
        if (type.GetString() == "bot_started")
        {
            var id = update.GetProperty("user").GetProperty("user_id").GetInt64();
            reason = "accepted_start";
            return new(id, "/start", $"start:{id}:{update.GetProperty("timestamp").GetRawText()}");
        }
        if (type.GetString() != "message_created") return null;
        var message = update.GetProperty("message");
        var recipient = message.GetProperty("recipient");
        if (!recipient.TryGetProperty("chat_type", out var chatType) ||
            !string.Equals(chatType.GetString(), "dialog", StringComparison.OrdinalIgnoreCase))
        { reason = "not_direct_dialog"; return null; }
        var sender = message.GetProperty("sender");
        if (sender.TryGetProperty("is_bot", out var isBot) && isBot.ValueKind == JsonValueKind.True)
        { reason = "bot_sender"; return null; }
        var body = message.GetProperty("body");
        var text = body.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(text)) { reason = "no_text"; return null; }
        reason = "accepted_message";
        return new(sender.GetProperty("user_id").GetInt64(), text, "message:" + body.GetProperty("mid").GetString());
    }
}
