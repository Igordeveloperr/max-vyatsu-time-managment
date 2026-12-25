using System.Security.Cryptography;
using System.Text;
using Vyatgu.Time.Core;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class AuthenticationTests
{
    private const string Token = "test-token-not-a-secret";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-28T09:00:00Z");
    private static string Sign(long timestamp, string user = "{\"id\":42}")
    {
        var data = $"auth_date={timestamp}\nuser={user}";
        var secret = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(Token));
        var hash = Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(data)));
        return $"user={Uri.EscapeDataString(user)}&auth_date={timestamp}&hash={hash}";
    }

    [Fact]
    public void AcceptsValidIdentity() => Assert.Equal(42,
        MaxAuthentication.Validate(Sign(Now.ToUnixTimeSeconds()), Token, Now, TimeSpan.FromMinutes(15)));

    [Fact]
    public void RejectsTamperedIdentity() => Assert.Throws<DomainException>(() =>
        MaxAuthentication.Validate(Sign(Now.ToUnixTimeSeconds()).Replace("42", "43"), Token, Now, TimeSpan.FromMinutes(15)));

    [Fact]
    public void RejectsDuplicateParameters() => Assert.Throws<DomainException>(() =>
        MaxAuthentication.Validate(Sign(Now.ToUnixTimeSeconds()) + "&user=%7B%22id%22%3A43%7D", Token, Now, TimeSpan.FromMinutes(15)));

    [Fact]
    public void RejectsExpiredIdentity() => Assert.Throws<DomainException>(() =>
        MaxAuthentication.Validate(Sign(Now.AddHours(-1).ToUnixTimeSeconds()), Token, Now, TimeSpan.FromMinutes(15)));

    [Fact]
    public void RejectsFutureIdentity() => Assert.Throws<DomainException>(() =>
        MaxAuthentication.Validate(Sign(Now.AddHours(1).ToUnixTimeSeconds()), Token, Now, TimeSpan.FromMinutes(15)));
}
