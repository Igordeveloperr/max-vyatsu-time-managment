using System.Net;
using System.Text.Json;
using Vyatgu.Time.Core;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class AssistantProviderTests
{
    private sealed class Handler(AiProvider provider, HttpStatusCode status) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("synthetic-access-token", request.Headers.Authorization?.Parameter);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("GigaChat-2-Pro", body.RootElement.GetProperty("model").GetString());
            var format = body.RootElement.GetProperty("response_format");
            Assert.Equal(provider == AiProvider.GigaChat ? "json_schema" : "json_object", format.GetProperty("type").GetString());
            if (provider == AiProvider.GigaChat)
            {
                Assert.True(format.GetProperty("strict").GetBoolean());
                Assert.Contains(format.GetProperty("schema").GetProperty("required").EnumerateArray(), p => p.GetString() == "change");
                Assert.False(format.TryGetProperty("json_schema", out _));
            }
            return new(status) { Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = "{\"text\":\"Уточните срок\",\"change\":null,\"query\":null}" } } }
            })) };
        }
    }

    [Theory]
    [InlineData(AiProvider.OpenAiCompatible, HttpStatusCode.OK)]
    [InlineData(AiProvider.GigaChat, HttpStatusCode.OK)]
    [InlineData(AiProvider.GigaChat, HttpStatusCode.Unauthorized)]
    [InlineData(AiProvider.GigaChat, HttpStatusCode.TooManyRequests)]
    public async Task ProviderRequestAndAuthenticationFailuresAreHandled(AiProvider provider, HttpStatusCode status)
    {
        var database = Path.Combine(Path.GetTempPath(), $"vyatgu-ai-{Guid.NewGuid():N}.db");
        var store = new SqliteWorkspaceStore($"Data Source={database};Pooling=False");
        await store.InitializeAsync();
        using var http = new HttpClient(new Handler(provider, status));
        var service = new WorkspaceService(store, TimeProvider.System);
        var options = new AiOptions
        {
            Provider = provider, Endpoint = "https://example.test/chat/completions",
            Model = "GigaChat-2-Pro", ApiKey = "synthetic-access-token"
        };
        using var gate = new AiRequestGate(store, options, TimeProvider.System);
        var assistant = new Assistant(http, options, service, TimeProvider.System, store, gate, new(store, TimeProvider.System));
        try
        {
            var reply = await assistant.ReplyAsync(42, "Подготовка к семинару", default);
            if (status == HttpStatusCode.OK) Assert.Equal("Уточните срок", reply.Text);
            else if (status == HttpStatusCode.Unauthorized) Assert.Contains("токен", reply.Text);
            else Assert.Contains("лимит", reply.Text);
            Assert.DoesNotContain("synthetic-access-token", reply.Text);
            Assert.Empty((await service.GetAsync(42, default)).Tasks);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(database + suffix);
        }
    }
}
