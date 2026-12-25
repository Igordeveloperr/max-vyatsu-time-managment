using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vyatgu.Time.Infrastructure;

public sealed record AiCompletion(string? Content, string? Error = null, int? Tokens = null);
public sealed record AiPause(DateTimeOffset Until, string Reason);

/// <summary>One provider call at a time. Persistent reservations prevent retries from consuming quota twice.</summary>
public sealed class AiRequestGate(SqliteWorkspaceStore store, AiOptions options, TimeProvider clock) : IDisposable
{
    private readonly SemaphoreSlim queue = new(1, 1);

    public async Task<AiCompletion> CompleteAsync(HttpClient http, long userId, string requestId,
        object payload, CancellationToken ct)
    {
        var body = JsonDefaults.Serialize(payload);
        if (body.Length > options.MaxInputCharacters)
            return new(null, "Контекст слишком большой. Сократите запрос или начните новый диалог командой /reset.");
        if (!await queue.WaitAsync(TimeSpan.FromSeconds(options.QueueTimeoutSeconds), ct))
            return new(null, "ИИ занят другим запросом. Повторите немного позже; новый запрос провайдеру не отправлен.");
        try
        {
            var now = clock.GetUtcNow();
            var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                options.Endpoint + "\n" + options.Model + "\n" + options.ApiKey)));
            var pauseKey = "ai.pause:" + identity;
            var pauseJson = await store.GetRuntimeAsync(pauseKey, ct);
            if (pauseJson is not null && JsonDefaults.Deserialize<AiPause>(pauseJson) is { } pause && pause.Until > now)
                return new(null, pause.Reason);
            var callId = userId + ":" + requestId;
            // UTF-8 bytes + framing + output cap is a conservative local reservation, not a tokenizer.
            var reserved = checked(Encoding.UTF8.GetByteCount(body) + options.MaxOutputTokens + 256);
            var reservation = await store.ReserveAiAsync(callId, userId, reserved, options, now, ct);
            if (reservation.Cached is { } cached) return cached;
            if (reservation.Status != "reserved") return new(null, reservation.Status switch
            {
                "daily_limit" => "На сегодня достигнут локальный лимит обращений к ИИ. Команды и подтверждения продолжают работать.",
                "token_limit" => "Достигнут локальный дневной бюджет токенов. Запрос провайдеру не отправлен.",
                "minute_limit" => "Слишком частые обращения к ИИ. Подождите минуту; запрос провайдеру не отправлен.",
                _ => "Этот запрос уже обрабатывался. Повторно обращаться к ИИ не буду; проверьте результат или отправьте новый запрос."
            });
            var charged = reserved;
            AiCompletion result;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(http.Timeout);
                using var request = new HttpRequestMessage(HttpMethod.Post, options.Endpoint);
                if (!string.IsNullOrWhiteSpace(options.ApiKey)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    var error = response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized => "ИИ отклонил токен доступа. Обновите access_token и пересоздайте контейнер. Повторные вызовы приостановлены.",
                        HttpStatusCode.TooManyRequests => "Достигнут лимит провайдера ИИ. Вызовы временно приостановлены; команды работают.",
                        _ => $"ИИ временно недоступен (HTTP {(int)response.StatusCode}). Этот запрос автоматически повторяться не будет."
                    };
                    var delay = response.StatusCode == HttpStatusCode.Unauthorized ? TimeSpan.FromDays(1) :
                        response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } date ? date - now : TimeSpan.FromMinutes(1));
                    delay = TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 5, 86400));
                    await store.SetRuntimeAsync(pauseKey, JsonDefaults.Serialize(new AiPause(clock.GetUtcNow() + delay, error)), CancellationToken.None);
                    result = new(null, error);
                }
                else
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                    using var memory = new MemoryStream();
                    var buffer = new byte[4096];
                    int read;
                    while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                    {
                        if (memory.Length + read > 65536) throw new JsonException("AI response exceeds local size limit.");
                        await memory.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                    }
                    using var json = JsonDocument.Parse(memory.ToArray());
                    if (json.RootElement.TryGetProperty("usage", out var usage) && usage.TryGetProperty("total_tokens", out var total) &&
                        total.TryGetInt32(out var tokens) && tokens > 0) charged = tokens;
                    var choices = json.RootElement.GetProperty("choices");
                    if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                        throw new JsonException("AI response has no choices.");
                    var content = choices[0].GetProperty("message").GetProperty("content").GetString();
                    if (string.IsNullOrWhiteSpace(content)) throw new JsonException("AI response has no content.");
                    using var parsed = JsonDocument.Parse(content);
                    if (parsed.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a JSON object.");
                    result = new(content, Tokens: charged);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                // Never retry automatically: after a timeout the provider may have already charged tokens.
                result = new(null, "Не удалось получить корректный ответ ИИ. Изменения не применены; автоматического повтора не будет.");
                await store.SetRuntimeAsync(pauseKey, JsonDefaults.Serialize(new AiPause(clock.GetUtcNow().AddMinutes(1), result.Error!)), CancellationToken.None);
            }
            await store.CompleteAiAsync(callId, result, charged, CancellationToken.None);
            return result;
        }
        finally { queue.Release(); }
    }

    public void Dispose() => queue.Dispose();
}
