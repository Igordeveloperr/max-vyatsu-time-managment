using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

namespace Vyatgu.Time.Infrastructure;

public sealed class BrowserAccess(IMemoryCache cache)
{
    public string Issue(long userId)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        cache.Set("browser:" + token, userId, TimeSpan.FromMinutes(15));
        return token;
    }

    public bool TryValidate(string token, out long userId)
    {
        userId = 0;
        return token.Length == 32 && cache.TryGetValue("browser:" + token, out userId);
    }
}
