using System.Net;
using System.Text;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.Logging;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class MaxClientTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public async Task PollSendsMarkerAndAuthorizationHeader()
    {
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Contains("marker=123456", request.RequestUri!.Query);
            Assert.Equal("test", request.Headers.GetValues("Authorization").Single());
            Assert.DoesNotContain("test", request.RequestUri.Query);
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"updates\":[],\"marker\":123457}", Encoding.UTF8, "application/json") };
        }))
        { BaseAddress = new("https://example.test/") };
        var client = new MaxClient(http, new() { Token = "test" });
        using var result = await client.PollAsync("123456", default);
        Assert.Equal(123457, result.RootElement.GetProperty("marker").GetInt64());
    }

    [Fact]
    public async Task Http200WithFailureIsNotTreatedAsSuccess()
    {
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.OK)
        { Content = new StringContent("{\"success\":false,\"code\":\"some.error\"}", Encoding.UTF8, "application/json") }))
        { BaseAddress = new("https://example.test/") };
        var client = new MaxClient(http, new() { Token = "test" });
        var error = await Assert.ThrowsAsync<MaxRequestException>(() => client.SendAsync(42, "Hello", default));
        Assert.Equal(HttpStatusCode.OK, error.StatusCode);
        Assert.Equal("some.error", error.ApiCode);
        Assert.Equal("api", error.Category);
    }

    private sealed class CaptureLogger : ILogger
    {
        public string Message { get; private set; } = "";
        public Exception? Exception { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        { Message = formatter(state, exception); Exception = exception; }
    }

    [Fact]
    public async Task RejectedTokenLogsStatusAndCodeWithoutCredentialsOrRawBody()
    {
        const string secret = "private-token-123";
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.Unauthorized)
        { Content = new StringContent("{\"code\":\"auth.invalid\",\"message\":\"private-token-123 private message\"}") }))
        { BaseAddress = new("https://example.test/") };
        var error = await Assert.ThrowsAsync<MaxRequestException>(() => new MaxClient(http, new() { Token = secret }).PollAsync(null, default));
        var logger = new CaptureLogger();
        MaxDiagnostics.LogFailure(logger, error, "polling", 2, 4);
        Assert.Contains("http_status=401", logger.Message);
        Assert.Contains("api_code=auth.invalid", logger.Message);
        Assert.Contains("operation=get_updates", logger.Message);
        Assert.DoesNotContain(secret, logger.Message);
        Assert.DoesNotContain("private message", logger.Message);
        Assert.Null(logger.Exception);
    }

    [Theory]
    [InlineData("private-token-123")]
    [InlineData("header\r\nAuthorization")]
    public async Task UnsafeErrorCodeIsNotRetained(string code)
    {
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.Forbidden)
        { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { code })) }))
        { BaseAddress = new("https://example.test/") };
        var error = await Assert.ThrowsAsync<MaxRequestException>(() => new MaxClient(http, new() { Token = "private-token-123" }).PollAsync(null, default));
        Assert.Null(error.ApiCode);
    }

    [Fact]
    public async Task HtmlErrorPageStillReportsHttpStatusWithoutLoggingBody()
    {
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.BadGateway)
        { Content = new StringContent("<html>secret upstream proxy error</html>") }))
        { BaseAddress = new("https://example.test/") };
        var error = await Assert.ThrowsAsync<MaxRequestException>(() => new MaxClient(http, new() { Token = "test" }).PollAsync(null, default));
        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
        Assert.Null(error.ApiCode);
    }

    [Fact]
    public async Task RateLimitRetainsRetryAfter()
    {
        using var http = new HttpClient(new Handler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"code\":\"rate.limit\"}") };
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(120));
            return response;
        }))
        { BaseAddress = new("https://example.test/") };
        var error = await Assert.ThrowsAsync<MaxRequestException>(() => new MaxClient(http, new() { Token = "test" }).PollAsync(null, default));
        Assert.Equal(120, error.RetryAfterSeconds);
    }

    [Fact]
    public async Task TlsFailureIsDistinguishedWithoutRetainingOriginalException()
    {
        using var http = new HttpClient(new Handler(_ => throw new HttpRequestException(
            HttpRequestError.SecureConnectionError, "contains private URL and token", new AuthenticationException("certificate rejected"))))
        { BaseAddress = new("https://example.test/") };
        var error = await Assert.ThrowsAsync<MaxRequestException>(() => new MaxClient(http, new() { Token = "test" }).PollAsync(null, default));
        Assert.Equal("tls", error.Category);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private", error.ToString());
    }

    [Fact]
    public void DnsFailureRetainsOnlyEnumDiagnostics()
    {
        var original = new HttpRequestException(HttpRequestError.NameResolutionError,
            "private hostname", new SocketException((int)SocketError.HostNotFound));
        var error = MaxRequestException.Transport("get_updates", original);
        Assert.Equal("dns", error.Category);
        Assert.Equal("HostNotFound", error.SocketError);
        Assert.DoesNotContain("private hostname", error.ToString());
    }

    [Fact]
    public async Task TimeoutIsDiagnosedAndCallerCancellationIsPreserved()
    {
        using var http = new HttpClient(new Handler(_ => throw new TaskCanceledException("private timeout details")))
        { BaseAddress = new("https://example.test/") };
        var client = new MaxClient(http, new() { Token = "test" });
        var error = await Assert.ThrowsAsync<MaxRequestException>(() => client.PollAsync(null, default));
        Assert.Equal("timeout", error.Category);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.PollAsync(null, cancellation.Token));
    }
}
