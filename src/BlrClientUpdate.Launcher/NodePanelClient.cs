using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlrClientUpdate.Launcher;

/// <summary>What the node tells anyone on this PC (<c>/api/health</c>).</summary>
public sealed record NodeHealth(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("setup_complete")] bool SetupComplete,
    [property: JsonPropertyName("onboarded")] bool Onboarded,
    [property: JsonPropertyName("connected")] bool Connected,
    [property: JsonPropertyName("servers_running")] int ServersRunning,
    [property: JsonPropertyName("servers_total")] int ServersTotal,
    [property: JsonPropertyName("players_online")] int PlayersOnline,
    [property: JsonPropertyName("nat")] NodeNat? Nat = null);

/// <summary>NAT traversal. A node before v1.11 doesn't send this.</summary>
/// <param name="Supported">The connected Main Server lists the node's game servers for it.</param>
public sealed record NodeNat(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("supported")] bool Supported,
    [property: JsonPropertyName("error")] string Error);

public sealed record NodeSettings(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("region")] string Region,
    [property: JsonPropertyName("public_host")] string PublicHost,
    [property: JsonPropertyName("max_servers")] int MaxServers,
    [property: JsonPropertyName("nat_enabled")] bool NatEnabled);

/// <summary><c>idle</c>, <c>waiting</c>, <c>approved</c> or <c>error</c>.</summary>
public sealed record NodeOnboarding(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("connected")] bool Connected,
    [property: JsonPropertyName("locked")] bool Locked);

public sealed class NodePanelException(string message) : Exception(message);

/// <summary>The same local API that the node's own page uses. Signed in only while the first setup runs.</summary>
public sealed class NodePanelClient : IDisposable
{
    private readonly HttpClient _http;

    public NodePanelClient(Uri page, HttpMessageHandler? handler = null)
    {
        // Never through a proxy: the node is on this PC.
        _http = new HttpClient(handler ?? new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = page,
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 1024 * 1024
        };
    }

    /// <summary>Returns <see langword="null"/> while the node does not answer.</summary>
    public async Task<NodeHealth?> GetHealthAsync(CancellationToken ct = default)
    {
        try
        {
            return await SendAsync<NodeHealth>(HttpMethod.Get, "api/health", null, ct);
        }
        catch (NodePanelException)
        {
            return null;
        }
    }

    public Task CreateOwnerAsync(string setupCode, string username, string password, CancellationToken ct = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, "api/setup/owner", new { code = setupCode, username, password }, ct);

    public Task LogInAsync(string username, string password, CancellationToken ct = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, "api/auth/login", new { username, password }, ct);

    public Task SaveSettingsAsync(NodeSettings settings, CancellationToken ct = default) =>
        SendAsync<JsonElement>(HttpMethod.Put, "api/settings", settings, ct);

    public Task SetNatAsync(bool enabled, CancellationToken ct = default) =>
        SendAsync<JsonElement>(HttpMethod.Put, "api/settings", new { nat_enabled = enabled }, ct);

    public Task<NodeOnboarding> GetOnboardingAsync(CancellationToken ct = default) =>
        SendAsync<NodeOnboarding>(HttpMethod.Get, "api/onboarding", null, ct);

    public Task<NodeOnboarding> RequestOnboardingAsync(CancellationToken ct = default) =>
        SendAsync<NodeOnboarding>(HttpMethod.Post, "api/onboarding/request", new { }, ct);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null)
            {
                // The node reads a body by its Content-Length.
                request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body));
                request.Content.Headers.ContentType = new("application/json");
            }

            using HttpResponseMessage response = await _http.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new NodePanelException(await ReadProblemAsync(response, ct));
            }

            return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new NodePanelException("The node gave no answer.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            throw new NodePanelException("The node does not answer.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new NodePanelException("The node does not answer.");
        }
    }

    private static async Task<string> ReadProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            JsonElement answer = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            return answer.GetProperty("detail").GetString() is { Length: > 0 } detail ? detail : "The node refused that.";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return $"The node refused that (HTTP {(int)response.StatusCode}).";
        }
    }

    public void Dispose() => _http.Dispose();
}
