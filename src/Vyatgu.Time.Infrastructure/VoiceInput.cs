using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Vyatgu.Time.Infrastructure;

public sealed record VoiceResult(string? Text, string? Error = null, bool RefreshUrl = false);

public sealed class VoiceInput(IHttpClientFactory clients, string endpoint, ILogger<VoiceInput> logger)
{
    private const int MaxSize = 8 * 1024 * 1024;

    // The media URL comes from MAX. Pin the actual connection to a public address,
    // including after redirects. Never pass bot credentials to a media server.
    public static SocketsHttpHandler MediaHandler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ConnectCallback = async (context, ct) =>
        {
            var target = context.DnsEndPoint;
            var addresses = await Dns.GetHostAddressesAsync(target.Host, ct);
            foreach (var address in addresses.Where(IsPublic).OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(address, target.Port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException) { socket.Dispose(); }
                catch { socket.Dispose(); throw; }
            }
            throw new HttpRequestException("No reachable public media address.");
        }
    };

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 16)
            return (bytes[0] & 0xe0) == 0x20 && !address.IsIPv6Teredo &&
                !(bytes[0] == 0x20 && bytes[1] == 0x02) &&
                !(bytes[0] == 0x20 && bytes[1] == 1 && bytes[2] == 0x0d && bytes[3] == 0xb8);
        return bytes[0] is not (0 or 10 or 127 or >= 224) &&
            !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127) &&
            !(bytes[0] == 169 && bytes[1] == 254) &&
            !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
            !(bytes[0] == 192 && (bytes[1] == 168 || bytes[1] == 0)) &&
            !(bytes[0] == 198 && bytes[1] is 18 or 19);
    }

    public async Task<VoiceResult> RecognizeAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var media = clients.CreateClient("voice-media");
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return Failed("invalid_url");
            for (var hop = 0; hop <= 3; hop++)
            {
                if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    uri.HostNameType != UriHostNameType.Dns) return Failed("invalid_url");
                using var response = await media.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    uri = new Uri(uri, location);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    return Failed("download", (int)response.StatusCode) with
                    {
                        RefreshUrl = response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone
                    };
                if (response.Content.Headers.ContentLength > MaxSize) return Failed("size");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var audio = new MemoryStream();
                var buffer = new byte[32768];
                int count;
                while ((count = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    if (audio.Length + count > MaxSize) return Failed("size");
                    audio.Write(buffer, 0, count);
                }
                if (audio.Length == 0) return Failed("empty_audio");
                logger.LogInformation("MAX voice downloaded: bytes={Bytes}; redirects={Redirects}.", audio.Length, hop);
                return await DecodeAsync(audio.ToArray(), ct);
            }
            return Failed("redirect");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UriFormatException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Failed("download");
        }
    }

    public async Task<string?> TranscribeAsync(byte[] audio, CancellationToken ct) =>
        (await DecodeAsync(audio, ct)).Text;

    private async Task<VoiceResult> DecodeAsync(byte[] audio, CancellationToken ct)
    {
        if (audio.Length is 0 or > MaxSize) return Failed("size");
        try
        {
            using var speech = clients.CreateClient("voice-local");
            using var result = await speech.PostAsync(endpoint, new ByteArrayContent(audio), ct);
            if (!result.IsSuccessStatusCode)
                return Failed(result.StatusCode == HttpStatusCode.RequestEntityTooLarge ? "size" :
                    result.StatusCode == HttpStatusCode.UnprocessableEntity ? "decode" : "service", (int)result.StatusCode);
            var json = await result.Content.ReadFromJsonAsync<JsonElement>(ct);
            var text = json.GetProperty("text").GetString();
            if (string.IsNullOrWhiteSpace(text)) return Failed("silence");
            logger.LogInformation("Voice recognized: characters={Characters}.", text.Length);
            return new(text);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidOperationException or KeyNotFoundException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Failed("service");
        }
    }

    private VoiceResult Failed(string stage, int? status = null)
    {
        logger.LogWarning("Voice failed: stage={Stage}; http_status={Status}.", stage, status);
        return new(null, stage switch
        {
            "size" => "Запись слишком длинная. Отправь голосовое до 1 минуты и 8 МБ.",
            "silence" => "В записи не удалось разобрать речь. Попробуй ещё раз поближе к микрофону.",
            "decode" => "Не удалось открыть формат записи. Попробуй записать сообщение заново в MAX.",
            "service" => "Сервис распознавания временно недоступен. Попробуй позже.",
            _ => "Не удалось загрузить запись из MAX. Отправь новое голосовое."
        });
    }
}
