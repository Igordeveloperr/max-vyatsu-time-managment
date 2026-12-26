using System.Net.Http.Json;
using System.Text.Json;

namespace Vyatgu.Time.Infrastructure;

public sealed class MaxOptions
{
    public bool Enabled { get; set; }
    public string Token { get; set; } = "";
    public string BaseUrl { get; set; } = "https://platform-api2.max.ru/";
}

public sealed class MaxClient(HttpClient http, MaxOptions options)
{
    public async Task<JsonDocument> PollAsync(string? marker, CancellationToken ct)
    {
        var path = "updates?timeout=30&limit=100&types=message_created,bot_started,message_callback";
        if (marker is not null) path += "&marker=" + Uri.EscapeDataString(marker);
        return await RequestAsync(HttpMethod.Get, path, null, "get_updates", ct);
    }

    public async Task<(long BotId, string? Username, int WebhookCount)> DescribeAsync(CancellationToken ct)
    {
        using var me = await RequestAsync(HttpMethod.Get, "me", null, "get_bot_info", ct);
        using var subscriptions = await RequestAsync(HttpMethod.Get, "subscriptions", null, "get_subscriptions", ct);
        var root = me.RootElement;
        var username = root.TryGetProperty("username", out var name) ? name.GetString() : null;
        var count = subscriptions.RootElement.TryGetProperty("subscriptions", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.GetArrayLength() : 0;
        return (root.GetProperty("user_id").GetInt64(), username, count);
    }

    public Task<JsonDocument> GetSubscriptionsAsync(CancellationToken ct) =>
        RequestAsync(HttpMethod.Get, "subscriptions", null, "get_subscriptions", ct);

    public async Task DeleteSubscriptionAsync(string url, CancellationToken ct)
    {
        using var response = await RequestAsync(HttpMethod.Delete,
            "subscriptions?url=" + Uri.EscapeDataString(url), null, "delete_subscription", ct);
    }

    public async Task<string?> RefreshAudioAsync(string messageId, long owner, CancellationToken ct)
    {
        using var response = await RequestAsync(HttpMethod.Get, "messages/" + Uri.EscapeDataString(messageId), null, "get_audio_message", ct);
        var message = response.RootElement;
        if (!message.TryGetProperty("sender", out var sender) || sender.GetProperty("user_id").GetInt64() != owner ||
            !message.GetProperty("body").TryGetProperty("attachments", out var attachments)) return null;
        foreach (var attachment in attachments.EnumerateArray())
            if (attachment.GetProperty("type").GetString() == "audio") return MaxUpdateParser.AudioUrl(attachment);
        return null;
    }

    public async Task AnswerCallbackAsync(string callbackId, CancellationToken ct)
    {
        using var response = await RequestAsync(HttpMethod.Post, "answers?callback_id=" + Uri.EscapeDataString(callbackId),
            new { notification = "Обработано" }, "answer_callback", ct);
    }

    public async Task ShowAsync(long userId, MenuPage page, string? callbackId, CancellationToken ct)
    {
        var body = new
        {
            text = FormatPage(page.Text),
            format = "html",
            attachments = new[]
            {
                new { type = "inline_keyboard", payload = new
                {
                    buttons = page.Rows.Select(row => row.Select(b => new { type = "callback", text = b.Text, payload = b.Payload }))
                } }
            }
        };
        if (callbackId is not null)
        {
            try
            {
                using var answer = await RequestAsync(HttpMethod.Post, "answers?callback_id=" + Uri.EscapeDataString(callbackId),
                    new { message = body }, "answer_callback", ct);
                return;
            }
            catch (MaxRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.BadRequest or
                System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden)
            {
                // An expired button can no longer update its message. Send the page separately.
            }
        }
        using var response = await RequestAsync(HttpMethod.Post, $"messages?user_id={userId}", body, "send_message", ct);
    }

    private static string FormatPage(string text)
    {
        var lines = text.Split('\n');
        var body = new System.Text.StringBuilder();
        foreach (var line in lines)
        {
            var safe = System.Net.WebUtility.HtmlEncode(line);
            if (body.Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(line, @"^(?:Пн|Вт|Ср|Чт|Пт|Сб|Вс) · "))
                safe = $"<b>{safe}</b>";
            else if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^(?:[A-F0-9]{32}|(?:(?:Пн|Вт|Ср|Чт|Пт|Сб|Вс) )?[·■▣●◩]+|   \d\d(?:    \d\d)+)$"))
                safe = $"<code>{line}</code>";
            else if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^\d{2}:\d{2}–\d{2}:\d{2}"))
                safe = $"<b>{safe[..11]}</b>{safe[11..]}";
            if (body.Length + safe.Length + 2 > 3990)
            {
                body.Append("…");
                break;
            }
            body.Append(safe).Append('\n');
        }
        return body.ToString().TrimEnd();
    }

    public async Task SendAsync(long userId, string text, CancellationToken ct, Guid? proposalId = null)
    {
        var first = true;
        foreach (var part in text.Chunk(3500))
        {
            var body = new Dictionary<string, object?> { ["text"] = new string(part) };
            if (first && proposalId is { } id)
                body["attachments"] = new[]
                {
                    new { type = "inline_keyboard", payload = new { buttons = new[]
                    {
                        new[]
                        {
                            new { type = "callback", text = "Применить", payload = "confirm:" + id },
                            new { type = "callback", text = "Изменить", payload = "edit:" + id }
                        },
                        new[]
                        {
                            new { type = "callback", text = "Отмена", payload = "reject:" + id }
                        }
                    } } }
                };
            using var response = await RequestAsync(HttpMethod.Post, $"messages?user_id={userId}", body, "send_message", ct);
            first = false;
            await Task.Delay(550, ct);
        }
    }

    private async Task<JsonDocument> RequestAsync(HttpMethod method, string path, object? body, string operation, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(http.Timeout);
        var requestToken = timeout.Token;
        try
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add("Authorization", options.Token);
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken);
            if (!response.IsSuccessStatusCode)
            {
                var apiCode = await ReadErrorCodeAsync(response, requestToken);
                var retryAfter = response.Headers.RetryAfter;
                var delay = retryAfter?.Delta ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);
                var seconds = delay is { } interval ? (int?)Math.Clamp(Math.Ceiling(interval.TotalSeconds), 0, 3600) : null;
                throw new MaxRequestException(operation, response.StatusCode, "http", apiCode, retryAfterSeconds: seconds);
            }
            JsonDocument document;
            try { document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(requestToken), cancellationToken: requestToken); }
            catch (JsonException) { throw new MaxRequestException(operation, response.StatusCode, "invalid_json"); }
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                throw new MaxRequestException(operation, response.StatusCode, "invalid_json");
            }
            if (document.RootElement.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            {
                var apiCode = SafeCode(document.RootElement);
                document.Dispose();
                throw new MaxRequestException(operation, response.StatusCode, "api", apiCode);
            }
            return document;
        }
        catch (MaxRequestException) { throw; }
        catch (FormatException)
        { throw new MaxRequestException(operation, null, "configuration", transportError: "InvalidHeaderFormat"); }
        catch (HttpRequestException ex) { throw MaxRequestException.Transport(operation, ex); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new MaxRequestException(operation, null, "timeout"); }
    }

    private async Task<string?> ReadErrorCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        // Bound error-body reads. Messages, headers and the raw body are never logged or retained.
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[16 * 1024];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct);
            if (read == 0) break;
            length += read;
        }
        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            return SafeCode(document.RootElement);
        }
        catch (JsonException) { return null; }
    }

    private string? SafeCode(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("code", out var code) ||
            code.ValueKind != JsonValueKind.String) return null;
        var value = code.GetString();
        if (string.IsNullOrEmpty(value) || value.Length > 80 ||
            value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) ||
            (!string.IsNullOrEmpty(options.Token) && value.Contains(options.Token, StringComparison.Ordinal))) return null;
        return value;
    }
}
