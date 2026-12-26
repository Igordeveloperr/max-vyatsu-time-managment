using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Vyatgu.Time.Core;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class MaxPollingWorkerTests
{
    private sealed class Handler(bool initialWebhook, Guid? expiredCallbackProposal, bool voiceFlow = false)
        : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        public List<string> Replies { get; } = [];
        public TaskCompletionSource<bool> Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? SentText { get; private set; }
        private int polls;
        private bool webhookActive = initialWebhook;
        public bool WebhookRemoved { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/clip.ogg") return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            if (path == "/recognize") return Json("""{"text":"Сегодня у меня есть вообще занятия, братан?"}""");
            if (path == "/me") return Json("""{"user_id":900,"username":"test_bot"}""");
            if (path == "/subscriptions")
            {
                if (request.Method == HttpMethod.Delete)
                {
                    Assert.Contains("url=https%3A%2F%2Fexample.test%2Flegacy-webhook", request.RequestUri.Query);
                    webhookActive = false;
                    WebhookRemoved = true;
                    return Json("""{"success":true}""");
                }
                return Json(webhookActive
                    ? """{"subscriptions":[{"url":"https://example.test/legacy-webhook","update_types":["message_created"]}]}"""
                    : """{"subscriptions":[]}""");
            }
            if (path == "/messages")
            {
                Assert.Contains("user_id=42", request.RequestUri.Query);
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                SentText = document.RootElement.GetProperty("text").GetString();
                Replies.Add(SentText!);
                return Json("""{"message":{}}""");
            }
            if (path == "/answers") return new(HttpStatusCode.BadRequest)
                { Content = new StringContent("{\"code\":\"callback.expired\"}") };
            Assert.False(webhookActive);
            if (Interlocked.Increment(ref polls) == 1)
            {
                if (voiceFlow) return Json("""
                    {"updates":[
                      {"update_type":"message_created","message":{"recipient":{"chat_type":"dialog"},"sender":{"user_id":42},
                       "body":{"mid":"reset","text":"/reset"}}},
                      {"update_type":"message_created","message":{"recipient":{"chat_type":"dialog"},"sender":{"user_id":42},
                       "body":{"mid":"start","text":"/start"}}},
                      {"update_type":"message_created","message":{"recipient":{"chat_type":"dialog"},"sender":{"user_id":42},
                       "body":{"mid":"voice","attachments":[{"type":"audio","payload":{"url":"https://media.example.test/clip.ogg"}}]}}}
                    ],"marker":12345}
                    """);
                if (expiredCallbackProposal is { } proposalId) return Json(JsonSerializer.Serialize(new
                {
                    updates = new[] { new { update_type = "message_callback", callback = new
                    { callback_id = "expired-test", user = new { user_id = 42 }, payload = "confirm:" + proposalId } } },
                    marker = 12345
                }));
                return Json("""
                    {"updates":[{"update_type":"message_created","message":{
                    "recipient":{"chat_type":"dialog"},"sender":{"user_id":42,"is_bot":false},
                    "body":{"mid":"integration-message","text":"/help"}}}],"marker":12345}
                    """);
            }
            Assert.Contains("marker=12345", request.RequestUri.Query);
            Acknowledged.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new OperationCanceledException(ct);
        }

        private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    }

    [Fact]
    public async Task ResetThenStartThenVoiceReturnsTheLessonScheduleWithoutProviderCalls()
    {
        var database = Path.Combine(Path.GetTempPath(), $"vyatgu-voice-{Guid.NewGuid():N}.db");
        var clock = TimeProvider.System;
        var store = new SqliteWorkspaceStore($"Data Source={database};Pooling=False", clock);
        await store.InitializeAsync();
        using var handler = new Handler(false, null, voiceFlow: true);
        using var http = new HttpClient(handler) { BaseAddress = new("https://example.test/") };
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var max = new MaxOptions { Enabled = true, Token = "test" };
        var ai = new AiOptions { Endpoint = "https://example.test/ai", Model = "test", Provider = AiProvider.GigaChat };
        using var gate = new AiRequestGate(store, ai, clock);
        var assistant = new Assistant(http, ai, new(store, clock), clock, store, gate, new(store, clock));
        using var worker = new MaxPollingWorker(new(http, max), max, store, assistant,
            NullLogger<MaxPollingWorker>.Instance, new(cache), new(store, clock),
            new(handler, "http://voice:8090/recognize", NullLogger<VoiceInput>.Instance));
        try
        {
            await worker.StartAsync(default);
            await handler.Acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(3, handler.Replies.Count);
            Assert.Contains("очищен", handler.Replies[0]);
            Assert.Contains("ВятГУ Time", handler.Replies[1]);
            Assert.StartsWith("<b>Пары", handler.Replies[2]);
            Assert.Contains("занятия, братан?", handler.Replies[2]);
            Assert.Equal(0, (await store.AiUsageAsync(42, clock.GetUtcNow(), default)).GlobalCalls);
            Assert.True(await store.WasProcessedAsync("message:voice", default));
        }
        finally
        {
            await worker.StopAsync(default);
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(database + suffix);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PollingReceivesCommandSendsReplyAndAdvancesCursor(bool initialWebhook, bool expiredCallback)
    {
        var database = Path.Combine(Path.GetTempPath(), $"vyatgu-polling-{Guid.NewGuid():N}.db");
        var store = new SqliteWorkspaceStore($"Data Source={database};Pooling=False");
        await store.InitializeAsync();
        var service = new WorkspaceService(store, TimeProvider.System);
        Guid? proposalId = expiredCallback ? (await service.PreviewAsync(42, new("note.upsert",
            Note: new(Guid.Empty, "Callback test")), default)).Proposal.Id : null;
        using var handler = new Handler(initialWebhook, proposalId);
        using var http = new HttpClient(handler) { BaseAddress = new("https://example.test/") };
        using var aiHttp = new HttpClient();
        var options = new MaxOptions { Enabled = true, Token = "synthetic-test-token" };
        var aiOptions = new AiOptions();
        using var gate = new AiRequestGate(store, aiOptions, TimeProvider.System);
        var assistant = new Assistant(aiHttp, aiOptions, new(store, TimeProvider.System), TimeProvider.System,
            store, gate, new(store, TimeProvider.System));
        using var worker = new MaxPollingWorker(new(http, options), options, store, assistant, NullLogger<MaxPollingWorker>.Instance);
        try
        {
            await worker.StartAsync(default);
            await handler.Acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains(expiredCallback ? "сохранены" : "ВятГУ Time", handler.SentText);
            Assert.True(await store.WasProcessedAsync(expiredCallback ? "callback:expired-test" : "message:integration-message", default));
            if (expiredCallback) Assert.Single((await service.GetAsync(42, default)).Notes);
            Assert.Equal("12345", await store.GetRuntimeAsync("max.marker", default));
            Assert.Equal(initialWebhook, handler.WebhookRemoved);
        }
        finally
        {
            await worker.StopAsync(default);
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(database + suffix);
        }
    }
}
