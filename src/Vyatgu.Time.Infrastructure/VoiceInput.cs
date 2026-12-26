using System.Net.Http.Json;
using System.Text.Json;

namespace Vyatgu.Time.Infrastructure;

public sealed class VoiceInput(IHttpClientFactory clients, string endpoint)
{
    private const int MaxSize = 8 * 1024 * 1024;

    public async Task<string?> RecognizeAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            !(uri.Host.EndsWith(".max.ru", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".vkuseraudio.net", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".vk-cdn.net", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".userapi.com", StringComparison.OrdinalIgnoreCase))) return null;
        try
        {
            using var media = clients.CreateClient("voice-media");
            using var response = await media.GetAsync(uri, ct);
            if (!response.IsSuccessStatusCode) return null;
            var audio = await response.Content.ReadAsByteArrayAsync(ct);
            if (audio.Length is 0 or > MaxSize) return null;
            return await TranscribeAsync(audio, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<string?> TranscribeAsync(byte[] audio, CancellationToken ct)
    {
        if (audio.Length is 0 or > MaxSize) return null;
        try
        {
            using var speech = clients.CreateClient("voice-local");
            using var result = await speech.PostAsync(endpoint, new ByteArrayContent(audio), ct);
            if (!result.IsSuccessStatusCode) return null;
            var json = await result.Content.ReadFromJsonAsync<JsonElement>(ct);
            var text = json.GetProperty("text").GetString();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
