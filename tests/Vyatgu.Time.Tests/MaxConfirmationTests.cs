using System.Net;
using System.Text.Json;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class MaxConfirmationTests
{
    private sealed class Handler(Guid id) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var buttons = body.RootElement.GetProperty("attachments")[0].GetProperty("payload").GetProperty("buttons");
            Assert.Equal("confirm:" + id, buttons[0][0].GetProperty("payload").GetString());
            Assert.Equal("edit:" + id, buttons[0][1].GetProperty("payload").GetString());
            Assert.Equal("reject:" + id, buttons[1][0].GetProperty("payload").GetString());
            return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    [Fact]
    public async Task ProposalProducesButtonsBoundToItsIdentity()
    {
        var id = Guid.NewGuid();
        using var http = new HttpClient(new Handler(id)) { BaseAddress = new("https://example.test/") };
        await new MaxClient(http, new() { Token = "synthetic" }).SendAsync(42, "Применить?", default, id);
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("reject")]
    [InlineData("edit")]
    public void CallbackCarriesActorAndProposalIdentity(string action)
    {
        var id = Guid.NewGuid();
        using var update = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            update_type = "message_callback", callback = new
            { callback_id = "synthetic-callback", user = new { user_id = 42 }, payload = action + ":" + id }
        }));
        var result = MaxUpdateParser.Parse(update.RootElement, out var reason);
        Assert.Equal("accepted_callback", reason);
        Assert.Equal($"/{action} {id}", result!.Text);
        Assert.Equal(42, result.UserId);
        Assert.Equal("synthetic-callback", result.CallbackId);
    }
}
