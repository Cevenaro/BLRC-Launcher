using System.Net.WebSockets;
using System.Text;
using BlrClientUpdate.Launcher;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BlrClientUpdate.Tests;

public sealed class PlayersOnlineTests
{
    [Theory]
    [InlineData("""{"type":"players_online","players":12}""", 12)]
    [InlineData("""{"type":"players_online","players":0}""", 0)]
    [InlineData("""{"type":"players_online","players":-1}""", null)]
    [InlineData("""{"type":"players_online"}""", null)]
    [InlineData("""{"type":"error","error":"login failed"}""", null)]
    [InlineData("no json", null)]
    public async Task ReadsTheNumberThatMainSends(string reply, int? expected)
    {
        string question = string.Empty;
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using WebApplication main = builder.Build();
        main.Urls.Add("http://127.0.0.1:0");
        main.UseWebSockets();
        main.Map("/helper", async context =>
        {
            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            byte[] message = new byte[1024];
            WebSocketReceiveResult received = await socket.ReceiveAsync(message, CancellationToken.None);
            question = Encoding.UTF8.GetString(message, 0, received.Count);
            await socket.SendAsync(Encoding.UTF8.GetBytes(reply), WebSocketMessageType.Text, true, CancellationToken.None);
        });
        await main.StartAsync();

        var helper = new UriBuilder(main.Urls.First()) { Scheme = "ws", Path = "/helper" };
        Assert.Equal(expected, await PlayersOnline.ReadAsync(helper.Uri, CancellationToken.None));
        Assert.Equal("""{"type":"players_online"}""", question);
    }

    [Theory]
    [InlineData("")]
    [InlineData("host.invalid")]
    public async Task HasNoNumberWhenTheServerCannotBeReached(string server)
        => Assert.Null(await PlayersOnline.ReadAsync(server, CancellationToken.None));

    [Fact]
    public void SaysOnePlayerCorrectly()
    {
        Assert.Equal("Currently there are 0 players online.", PlayersOnline.Describe(0));
        Assert.Equal("Currently there is 1 player online.", PlayersOnline.Describe(1));
        Assert.Equal("Currently there are 2 players online.", PlayersOnline.Describe(2));
    }
}
