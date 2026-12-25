using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public static class MaxAuthentication
{
    public static long Validate(string initData, string botToken, DateTimeOffset now, TimeSpan maximumAge)
    {
        if (string.IsNullOrWhiteSpace(botToken) || initData.Length > 16384) throw Unauthorized();
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in initData.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2) throw Unauthorized();
            var key = Uri.UnescapeDataString(pair[0].Replace('+', ' '));
            var value = Uri.UnescapeDataString(pair[1].Replace('+', ' '));
            if (!values.TryAdd(key, value)) throw Unauthorized();
        }
        if (!values.Remove("hash", out var supplied) || !values.TryGetValue("auth_date", out var timestamp) ||
            !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds < now.Subtract(maximumAge).ToUnixTimeSeconds() || seconds > now.AddSeconds(30).ToUnixTimeSeconds())
            throw Unauthorized();
        var check = string.Join('\n', values.Select(p => $"{p.Key}={p.Value}"));
        var secret = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(botToken));
        var expected = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(check));
        byte[] actual;
        try { actual = Convert.FromHexString(supplied); }
        catch (FormatException) { throw Unauthorized(); }
        if (!CryptographicOperations.FixedTimeEquals(expected, actual)) throw Unauthorized();
        if (!values.TryGetValue("user", out var user)) throw Unauthorized();
        try
        {
            using var document = JsonDocument.Parse(user);
            if (!document.RootElement.TryGetProperty("id", out var id) || !id.TryGetInt64(out var userId) || userId <= 0)
                throw Unauthorized();
            return userId;
        }
        catch (JsonException) { throw Unauthorized(); }
    }

    private static DomainException Unauthorized() => new("unauthorized", "Недействительные или устаревшие данные запуска MAX.");
}
