using System.Net;
using System.Text.Json;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class BotInteractionTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public string? Text { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var content = request.RequestUri.AbsolutePath == "/answers" ? body.RootElement.GetProperty("message") : body.RootElement;
            Assert.Equal("inline_keyboard", content.GetProperty("attachments")[0].GetProperty("type").GetString());
            Text = content.GetProperty("text").GetString();
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"message":{"body":{"mid":"sample"}}}""") };
        }
    }

    [Fact]
    public async Task MenuIsCompactAndEscapesUserContent()
    {
        Assert.Equal(4, BotMenu.MainRows.Sum(row => row.Length));
        var handler = new Handler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://example.test") };
        var max = new MaxClient(http, new() { Token = "test" });
        await max.ShowAsync(42, new("План <b>А</b>\n■▣··", BotMenu.MainRows), null, default);
        Assert.Contains("&lt;b&gt;", handler.Text);
        Assert.Contains("<code>■▣··</code>", handler.Text);
    }

    [Fact]
    public async Task NewQuestionsGetNewMessagesAndButtonsUpdateTheirOwnCard()
    {
        var handler = new Handler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://example.test") };
        var max = new MaxClient(http, new() { Token = "test" });
        var page = new MenuPage("Меню", BotMenu.MainRows);
        await max.ShowAsync(42, page, null, default);
        await max.ShowAsync(42, page, "callback", default);
        await max.ShowAsync(42, page, null, default);
        Assert.Equal(new[] { "POST /messages", "POST /answers", "POST /messages" }, handler.Calls);
    }

    [Fact]
    public void VoiceIsRecognizedOnlyInDirectMessages()
    {
        using var document = JsonDocument.Parse("""
            {"update_type":"message_created","message":{"sender":{"user_id":42},"recipient":{"chat_type":"dialog"},
            "body":{"mid":"voice","attachments":[{"type":"audio","payload":{"url":"https://media.max.ru/audio"}}]}}}
            """);
        var result = MaxUpdateParser.Parse(document.RootElement, out var reason);
        Assert.Equal("voice", reason);
        Assert.Equal("https://media.max.ru/audio", result!.AudioUrl);
        Assert.Equal(42, result.UserId);
    }
}
