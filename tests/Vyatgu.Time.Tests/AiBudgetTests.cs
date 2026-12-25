using System.Net;
using System.Text.Json;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class AiBudgetTests : IAsyncLifetime
{
    private readonly string database = Path.Combine(Path.GetTempPath(), $"vyatgu-budget-{Guid.NewGuid():N}.db");
    private SqliteWorkspaceStore store = null!;
    private readonly Clock clock = new();
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-12-28T09:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Handler(Func<int, HttpResponseMessage>? response = null) : HttpMessageHandler
    {
        public int Calls;
        public int InFlight;
        public int MaxInFlight;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var calls = Interlocked.Increment(ref Calls);
            var active = Interlocked.Increment(ref InFlight);
            MaxInFlight = Math.Max(MaxInFlight, active);
            try { await Task.Delay(20, ct); return response?.Invoke(calls) ?? Success(); }
            finally { Interlocked.Decrement(ref InFlight); }
        }
    }
    private static HttpResponseMessage Success() => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(new
    {
        choices = new[] { new { message = new { content = "{\"text\":\"Готово\",\"change\":null,\"query\":null}" } } },
        usage = new { total_tokens = 42 }
    })) };
    private static AiOptions Options() => new() { Endpoint = "https://example.test/chat", ApiKey = "synthetic-token" };
    private static object Payload(string value = "test") => new { messages = new[] { new { role = "user", content = value } }, max_tokens = 600 };
    public async Task InitializeAsync()
    { store = new($"Data Source={database};Pooling=False"); await store.InitializeAsync(); }
    public Task DisposeAsync()
    { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(database + suffix); return Task.CompletedTask; }

    [Fact]
    public async Task DailyUserLimitPreventsExtraHttpCalls()
    {
        var options = Options(); options.PerUserDailyRequestLimit = 1;
        using var handler = new Handler(); using var http = new HttpClient(handler); using var gate = new AiRequestGate(store, options, clock);
        Assert.Null((await gate.CompleteAsync(http, 42, "a", Payload(), default)).Error);
        Assert.Contains("лимит", (await gate.CompleteAsync(http, 42, "b", Payload(), default)).Error);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task GlobalLimitAppliesAcrossUsersAndSurvivesNewGate()
    {
        var options = Options(); options.DailyRequestLimit = 1;
        using var handler = new Handler(); using var http = new HttpClient(handler);
        using (var first = new AiRequestGate(store, options, clock)) await first.CompleteAsync(http, 42, "a", Payload(), default);
        using var second = new AiRequestGate(new($"Data Source={database};Pooling=False"), options, clock);
        Assert.Contains("лимит", (await second.CompleteAsync(http, 43, "b", Payload(), default)).Error);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task SameRequestUsesStoredCompletionAcrossRestarts()
    {
        var options = Options(); using var handler = new Handler(); using var http = new HttpClient(handler);
        AiCompletion first;
        using (var gate = new AiRequestGate(store, options, clock)) first = await gate.CompleteAsync(http, 42, "same", Payload(), default);
        using var restored = new AiRequestGate(store, options, clock);
        Assert.Equal(first, await restored.CompleteAsync(http, 42, "same", Payload(), default));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ReportedTokenUsageReplacesConservativeReservation()
    {
        var options = Options(); using var handler = new Handler(); using var http = new HttpClient(handler); using var gate = new AiRequestGate(store, options, clock);
        await gate.CompleteAsync(http, 42, "a", Payload(), default);
        var usage = await store.AiUsageAsync(42, options, clock.Now, default);
        Assert.Equal(42, usage.ChargedTokens);
        Assert.Equal(1, usage.GlobalCalls);
    }

    [Fact]
    public async Task TokenBudgetAndInputCapBlockBeforeHttp()
    {
        var options = Options(); options.DailyTokenLimit = 10;
        using var handler = new Handler(); using var http = new HttpClient(handler); using var gate = new AiRequestGate(store, options, clock);
        Assert.Contains("бюджет", (await gate.CompleteAsync(http, 42, "a", Payload(), default)).Error);
        options.DailyTokenLimit = 50000; options.MaxInputCharacters = 20;
        Assert.Contains("Контекст", (await gate.CompleteAsync(http, 42, "b", Payload(new string('a', 100)), default)).Error);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Provider429PausesFurtherCallsAcrossUsers()
    {
        var options = Options(); using var handler = new Handler(_ => new(HttpStatusCode.TooManyRequests)
        { Content = new StringContent("private provider body") });
        using var http = new HttpClient(handler); using var gate = new AiRequestGate(store, options, clock);
        var first = await gate.CompleteAsync(http, 42, "a", Payload(), default);
        var second = await gate.CompleteAsync(http, 43, "b", Payload(), default);
        Assert.Equal(first.Error, second.Error);
        Assert.DoesNotContain("private provider body", first.Error);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task TimeoutDoesNotRetryAndKeepsConservativeCharge()
    {
        var options = Options(); using var handler = new Handler(_ => throw new TaskCanceledException("secret details"));
        using var http = new HttpClient(handler); using var gate = new AiRequestGate(store, options, clock);
        var result = await gate.CompleteAsync(http, 42, "a", Payload(), default);
        await gate.CompleteAsync(http, 42, "a", Payload(), default);
        Assert.NotNull(result.Error); Assert.DoesNotContain("secret", result.Error);
        Assert.Equal(1, handler.Calls);
        Assert.True((await store.AiUsageAsync(42, options, clock.Now, default)).ChargedTokens > 42);
    }

    [Fact]
    public async Task RequestsAreSerializedAcrossUsers()
    {
        var options = Options(); using var handler = new Handler(); using var http = new HttpClient(handler); using var gate = new AiRequestGate(store, options, clock);
        var results = await Task.WhenAll(gate.CompleteAsync(http, 42, "a", Payload(), default), gate.CompleteAsync(http, 43, "b", Payload(), default));
        Assert.All(results, r => Assert.Null(r.Error));
        Assert.Equal(1, handler.MaxInFlight);
    }

    [Fact]
    public async Task EmptyChoicesReturnSafeErrorAndPauseFurtherRequests()
    {
        var options = Options(); using var handler = new Handler(_ => new(HttpStatusCode.OK)
        { Content = new StringContent("{\"choices\":[]}") });
        using var http = new HttpClient(handler); using var gate = new AiRequestGate(store, options, clock);
        Assert.NotNull((await gate.CompleteAsync(http, 42, "a", Payload(), default)).Error);
        Assert.NotNull((await gate.CompleteAsync(http, 43, "b", Payload(), default)).Error);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task UtcDayBoundaryResetsBudget()
    {
        var options = Options(); options.DailyRequestLimit = 1;
        using var handler = new Handler(); using var http = new HttpClient(handler); using var gate = new AiRequestGate(store, options, clock);
        await gate.CompleteAsync(http, 42, "a", Payload(), default);
        clock.Now = clock.Now.AddDays(1);
        Assert.Null((await gate.CompleteAsync(http, 42, "b", Payload(), default)).Error);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ChangedTokenDoesNotInheritAuthenticationPause()
    {
        var options = Options(); using var handler = new Handler(n => n == 1 ? new(HttpStatusCode.Unauthorized) : Success());
        using var http = new HttpClient(handler);
        using (var first = new AiRequestGate(store, options, clock)) await first.CompleteAsync(http, 42, "a", Payload(), default);
        options.ApiKey = "new-synthetic-token";
        using var second = new AiRequestGate(store, options, clock);
        Assert.Null((await second.CompleteAsync(http, 42, "b", Payload(), default)).Error);
        Assert.Equal(2, handler.Calls);
    }
}
