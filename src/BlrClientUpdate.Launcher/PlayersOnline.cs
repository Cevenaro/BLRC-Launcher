using System.Net.WebSockets;
using System.Text.Json;
using BlrClientUpdate.P2P;

namespace BlrClientUpdate.Launcher;

/// <summary>Asks a Main server how many players are logged in.</summary>
public static class PlayersOnline
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>Returns <see langword="null"/> when the server can't be reached or is too old to know the question.</summary>
    public static async Task<int?> ReadAsync(string serverTarget, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            return await ReadAsync(HelperSessionClient.BuildHelperWebSocketUri(serverTarget), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or ArgumentException ||
                                   (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    public static async Task<int?> ReadAsync(Uri helper, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(helper, ct).ConfigureAwait(false);
        await socket.SendAsync(
            """{"type":"players_online"}"""u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        var buffer = new byte[1024];
        WebSocketReceiveResult received = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
        return received.EndOfMessage ? ReadAnswer(buffer.AsSpan(0, received.Count)) : null;
    }

    public static string Describe(int players) => players == 1
        ? "Currently there is 1 player online."
        : $"Currently there are {players} players online.";

    private static int? ReadAnswer(ReadOnlySpan<byte> json)
    {
        try
        {
            Answer? answer = JsonSerializer.Deserialize<Answer>(json, JsonSerializerOptions.Web);
            return answer is { Type: "players_online", Players: >= 0 } ? answer.Players : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Answer(string? Type, int? Players);
}
