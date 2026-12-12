using System.Net.WebSockets;
using System.Text;
using AwesomeAssertions;
using WoD.Sdk.Beta.Be.Realtime.WebSockets;

namespace WoD.Sdk.Beta.Be.Web.Tests.Realtime;

/// <summary>The text receive loop: fragments are reassembled as bytes, decoded once, and bounded in size.</summary>
public sealed class WebSocketReceiveTextMessagesTests
{
    [Fact]
    public async Task A_multi_byte_character_split_across_frames_is_decoded_whole()
    {
        using var socket = new ScriptedWebSocket()
            .Frame([(byte)'a', 0xC3], endOfMessage: false) // the first byte of "é"
            .Frame([0xA9, (byte)'b'], endOfMessage: true);

        var messages = await Collect(socket);

        messages.Should().Equal("a\u00e9b");
    }

    [Fact]
    public async Task A_message_over_the_limit_closes_the_socket_with_message_too_big()
    {
        using var socket = new ScriptedWebSocket()
            .Frame(Encoding.UTF8.GetBytes("12345"), endOfMessage: false)
            .Frame(Encoding.UTF8.GetBytes("67890"), endOfMessage: true);

        var messages = await Collect(socket, maxMessageBytes: 8);

        messages.Should().BeEmpty();
        socket.ClosedWith.Should().Be(WebSocketCloseStatus.MessageTooBig);
    }

    [Fact]
    public async Task A_message_exactly_at_the_limit_is_delivered()
    {
        using var socket = new ScriptedWebSocket()
            .Frame(Encoding.UTF8.GetBytes("1234"), endOfMessage: false)
            .Frame(Encoding.UTF8.GetBytes("5678"), endOfMessage: true);

        var messages = await Collect(socket, maxMessageBytes: 8);

        messages.Should().Equal("12345678");
        socket.ClosedWith.Should().BeNull();
    }

    private static async Task<List<string>> Collect(ScriptedWebSocket socket, int maxMessageBytes = 64 * 1024)
    {
        var messages = new List<string>();
        await foreach (var message in socket.ReceiveTextMessagesAsync(maxMessageBytes: maxMessageBytes))
            messages.Add(message);

        return messages;
    }
}
