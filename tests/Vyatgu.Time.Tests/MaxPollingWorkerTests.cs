using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Vyatgu.Time.Core;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class MaxPollingWorkerTests
{
    private sealed class Handler(bool initialWebhook) : HttpMessageHandler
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
            Assert.False(webhookActive);
            if (Interlocked.Increment(ref polls) == 1)
                return Json("""
                    {"updates":[{"update_type":"message_created","message":{
                    "recipient":{"chat_type":"dialog"},"sender":{"user_id":42,"is_bot":false},
                    "body":{"mid":"integration-message","text":"/help"}}}],"marker":12345}
                    """);
            Assert.Contains("marker=12345", request.RequestUri.Query);
            Acknowledged.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new OperationCanceledException(ct);
        }

        private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PollingReceivesCommandSendsReplyAndAdvancesCursor(bool initialWebhook)
    {
        var database = Path.Combine(Path.GetTempPath(), $"vyatgu-polling-{Guid.NewGuid():N}.db");
        var store = new SqliteWorkspaceStore($"Data Source={database};Pooling=False");
        await store.InitializeAsync();
        using var handler = new Handler(initialWebhook);
        using var http = new HttpClient(handler) { BaseAddress = new("https://example.test/") };
        using var aiHttp = new HttpClient();
        var options = new MaxOptions { Enabled = true, Token = "synthetic-test-token" };
        var assistant = new Assistant(aiHttp, new(), new(store, TimeProvider.System), TimeProvider.System);
        using var worker = new MaxPollingWorker(new(http, options), options, store, assistant, NullLogger<MaxPollingWorker>.Instance);
        try
        {
            await worker.StartAsync(default);
            await handler.Acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("ВятГУ Time", handler.SentText);
            Assert.True(await store.WasProcessedAsync("message:integration-message", default));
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
