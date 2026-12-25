using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Vyatgu.Time.Core;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class MaxPollingWorkerTests
{
    private sealed class Handler(bool initialWebhook, Guid? expiredCallbackProposal) : HttpMessageHandler
    {
        public TaskCompletionSource<bool> Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? SentText { get; private set; }
        private int polls;
        private bool webhookActive = initialWebhook;
        public bool WebhookRemoved { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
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
                return Json("""{"message":{}}""");
            }
            if (path == "/answers") return new(HttpStatusCode.BadRequest)
                { Content = new StringContent("{\"code\":\"callback.expired\"}") };
            Assert.False(webhookActive);
            if (Interlocked.Increment(ref polls) == 1)
            {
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
