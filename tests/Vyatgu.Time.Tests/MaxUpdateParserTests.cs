using System.Text.Json;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class MaxUpdateParserTests
{
    private static JsonDocument Message(string kind, bool isBot = false, string? text = "/help") =>
        JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            update_type = "message_created", message = new
            {
                recipient = new { chat_type = kind }, sender = new { user_id = 42, is_bot = isBot },
                body = new { mid = "test-mid", text }
            }
        }));

    [Theory]
    [InlineData("dialog")]
    [InlineData("DIALOG")]
    public void DirectMessagesAreAccepted(string kind)
    {
        using var message = Message(kind);
        var incoming = MaxUpdateParser.Parse(message.RootElement, out var reason);
        Assert.Equal("accepted_message", reason);
        Assert.Equal(42, incoming!.UserId);
        Assert.Equal("/help", incoming.Text);
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("channel")]
    public void GroupsAndChannelsAreIgnored(string kind)
    {
        using var message = Message(kind);
        Assert.Null(MaxUpdateParser.Parse(message.RootElement, out var reason));
        Assert.Equal("not_direct_dialog", reason);
    }

    [Fact]
    public void OwnMessagesAreIgnored()
    {
        using var message = Message("dialog", true);
        Assert.Null(MaxUpdateParser.Parse(message.RootElement, out var reason));
        Assert.Equal("bot_sender", reason);
    }

    [Fact]
    public void AttachmentWithoutTextIsIgnored()
    {
        using var message = Message("dialog", text: null);
        Assert.Null(MaxUpdateParser.Parse(message.RootElement, out var reason));
        Assert.Equal("no_text", reason);
    }

    [Fact]
    public void StartButtonBecomesStartCommand()
    {
        using var message = JsonDocument.Parse("""{"update_type":"bot_started","user":{"user_id":42},"timestamp":123}""");
        Assert.Equal("/start", MaxUpdateParser.Parse(message.RootElement, out _)!.Text);
    }
}
