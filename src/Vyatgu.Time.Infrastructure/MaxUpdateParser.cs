using System.Text.Json;

namespace Vyatgu.Time.Infrastructure;

public sealed record IncomingMaxMessage(long UserId, string Text, string EventId, string? CallbackId = null,
    string? AudioUrl = null, string? Navigation = null);

public static class MaxUpdateParser
{
    public static IncomingMaxMessage? Parse(JsonElement update, out string reason)
    {
        reason = "unsupported_event";
        if (!update.TryGetProperty("update_type", out var type)) { reason = "missing_update_type"; return null; }
        if (type.GetString() == "message_callback")
        {
            var callback = update.GetProperty("callback");
            var payload = callback.TryGetProperty("payload", out var data) ? data.GetString() : null;
            var parts = payload?.Split(':', 2);
            if (parts is { Length: 2 } && parts[0] == "nav")
            {
                var navId = callback.GetProperty("callback_id").GetString()!;
                reason = "navigation";
                return new(callback.GetProperty("user").GetProperty("user_id").GetInt64(), "",
                    "callback:" + navId, navId, Navigation: parts[1]);
            }
            if (parts is not { Length: 2 } || parts[0] is not ("confirm" or "reject" or "edit") || !Guid.TryParse(parts[1], out var id))
            { reason = "unsupported_callback"; return null; }
            var callbackId = callback.GetProperty("callback_id").GetString()!;
            reason = "accepted_callback";
            return new(callback.GetProperty("user").GetProperty("user_id").GetInt64(),
                $"/{parts[0]} {id}", "callback:" + callbackId, callbackId);
        }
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
        if (string.IsNullOrWhiteSpace(text) && body.TryGetProperty("attachments", out var attachments) &&
            attachments.ValueKind == JsonValueKind.Array)
        {
            foreach (var attachment in attachments.EnumerateArray())
            {
                if (!attachment.TryGetProperty("type", out var kind) || kind.GetString() != "audio") continue;
                reason = "voice";
                return new(sender.GetProperty("user_id").GetInt64(), "", "message:" + body.GetProperty("mid").GetString(),
                    AudioUrl: AudioUrl(attachment) ?? "");
            }
        }
        if (string.IsNullOrWhiteSpace(text)) { reason = "no_text"; return null; }
        reason = "accepted_message";
        return new(sender.GetProperty("user_id").GetInt64(), text, "message:" + body.GetProperty("mid").GetString());
    }

    internal static string? AudioUrl(JsonElement attachment) =>
        attachment.TryGetProperty("payload", out var media) && media.ValueKind == JsonValueKind.Object &&
        media.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String ? url.GetString() : null;
}
