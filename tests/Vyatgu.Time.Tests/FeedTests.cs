using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Vyatgu.Time.Core;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class FeedTests : IAsyncLifetime
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 28, 8, 0, 0, TimeSpan.FromHours(3));
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }
    private sealed class FakeMax : HttpMessageHandler
    {
        public List<string> Texts { get; } = [];
        public bool Fail;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/messages?user_id=42", request.RequestUri!.PathAndQuery);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Texts.Add(doc.RootElement.GetProperty("text").GetString()!);
            Assert.Equal("inline_keyboard", doc.RootElement.GetProperty("attachments")[0].GetProperty("type").GetString());
            return new(Fail ? HttpStatusCode.BadGateway : HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private readonly Clock clock = new();
    private readonly FakeMax max = new();
    private readonly string file = Path.Combine(Path.GetTempPath(), $"feed-{Guid.NewGuid():N}.db");
    private SqliteWorkspaceStore store = null!;
    private WorkspaceService service = null!;
    private HttpClient http = null!;
    private FeedWorker worker = null!;
    public async Task InitializeAsync()
    {
        store = new($"Data Source={file};Pooling=False");
        await store.InitializeAsync();
        service = new(store, clock);
        var options = new MaxOptions { Enabled = true, Token = "fake" };
        http = new(max) { BaseAddress = new("https://example.test/") };
        worker = new(store, new(http, options), options, clock, NullLogger<FeedWorker>.Instance);
    }

    public Task DisposeAsync()
    {
        http.Dispose();
        worker.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(file + suffix);
        return Task.CompletedTask;
    }

    private async Task Apply(FeedRule rule, string action = "feed.set")
    {
        var preview = await service.PreviewAsync(42, new(action, Feed: rule), default);
        await service.ConfirmAsync(42, preview.Proposal.Id, default);
    }

    [Fact]
    public async Task AutoFeedCombinesOnlyNewItemsAtLocalDigestTimeAndSurvivesRestart()
    {
        await Apply(new("favt", DeliveryMode.Daily, DigestAt: new(18, 30)));
        clock.Now = clock.Now.AddHours(7);
        await store.CollectFeedAsync(42, clock.Now, default);
        await store.CollectFeedAsync(42, clock.Now, default);
        var items = await new SqliteWorkspaceStore($"Data Source={file};Pooling=False").InboxAsync(42, default);
        Assert.Equal(2, items.Length);
        Assert.All(items, e => Assert.Equal(clock.Now.AddHours(3.5), e.Due));
        await worker.DeliverAsync(clock.Now.AddHours(3), default);
        Assert.Empty(max.Texts);
        await worker.DeliverAsync(clock.Now.AddHours(3.5), default);
        await worker.DeliverAsync(clock.Now.AddHours(4), default);
        var sent = Assert.Single(max.Texts);
        Assert.Contains("хакатон", sent);
        Assert.Contains("SQL", sent);
        Assert.All(await store.InboxAsync(42, default), entry => Assert.Equal("sent", entry.Status));
    }

    [Fact]
    public async Task FilterAndSilenceRespectConfirmationAndIsolation()
    {
        var rule = new FeedRule("outlook", DeliveryMode.Instant, true);
        var proposal = await service.PreviewAsync(42, new("feed.set", Feed: rule), default);
        Assert.Empty((await service.GetAsync(42, default)).Subscriptions);
        await service.ConfirmAsync(42, proposal.Proposal.Id, default);
        await Apply(rule, "feed.receive");
        Assert.Equal("silent", Assert.Single(await store.InboxAsync(42, default)).Status);
        var test = await service.PreviewAsync(42, new("feed.test", Feed: rule), default);
        Assert.Empty(await store.DueFeedAsync(clock.Now, default));
        await service.ConfirmAsync(42, test.Proposal.Id, default);
        await service.ConfirmAsync(42, test.Proposal.Id, default);
        var ready = Assert.Single(await store.DueFeedAsync(clock.Now, default));
        Assert.True(ready.Item.IsTest);
        Assert.Empty(await store.InboxAsync(43, default, ready.Item.Id));
        await worker.DeliverAsync(clock.Now, default);
        Assert.Contains("Outlook", Assert.Single(max.Texts));
        await Apply(rule, "feed.test");
        await Apply(rule with { Mode = DeliveryMode.Off });
        await worker.DeliverAsync(clock.Now, default);
        Assert.Single(max.Texts);
        Assert.Empty((await service.GetAsync(42, default)).Subscriptions);
        await Assert.ThrowsAsync<DomainException>(() => Apply(rule, "feed.test"));
    }

    [Fact]
    public async Task DailyTestIsImmediateAndNormalMessageWaitsUntilTomorrow()
    {
        var rule = new FeedRule("career", DeliveryMode.Daily, DigestAt: new(7, 0));
        await Apply(rule);
        await Apply(rule, "feed.receive");
        await Apply(rule, "feed.test");
        await worker.DeliverAsync(clock.Now, default);
        Assert.Contains("тестовая", Assert.Single(max.Texts));
        var scheduled = Assert.Single(await store.InboxAsync(42, default), e => e.Status == "pending");
        Assert.Equal(clock.Now.AddHours(23), scheduled.Due);
    }

    [Fact]
    public async Task InvalidRulesRejectedAndFailuresDoNotLoop()
    {
        await Assert.ThrowsAsync<DomainException>(() => Apply(new("unknown", DeliveryMode.Instant)));
        await Assert.ThrowsAsync<DomainException>(() => Apply(new("library", DeliveryMode.Daily)));
        var rule = new FeedRule("library", DeliveryMode.Instant);
        await Apply(rule);
        await Apply(rule, "feed.receive");
        max.Fail = true;
        foreach (var offset in new[] { 0, 0, 1, 2, 3, 10 })
            await worker.DeliverAsync(clock.Now.AddMinutes(offset), default);
        Assert.Equal(3, max.Texts.Count);
        Assert.Equal("failed", Assert.Single(await store.InboxAsync(42, default)).Status);
    }
}
