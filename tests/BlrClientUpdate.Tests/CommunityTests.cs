using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using BlrClientUpdate.Launcher;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BlrClientUpdate.Tests;

public sealed class CommunityTests : IAsyncLifetime
{
    private static readonly HttpClient Browser = new(new SocketsHttpHandler { AllowAutoRedirect = true });

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"blr-community-tests-{Guid.NewGuid():N}");
    private readonly FakeSite _site = new();

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return _site.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _site.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task SignIn_KeepsTheLoginForTheNextStart()
    {
        using (CommunityService community = CreateService())
        {
            Assert.Null(community.Member);
            await SignInAsync(community);
            Assert.Equal(new CommunityMember("Dana", true), community.Member);
        }

        using CommunityService nextStart = CreateService();
        Assert.Equal(new CommunityMember("Dana", true), nextStart.Member);
        _site.Linked = false;
        await nextStart.RefreshMemberAsync(CancellationToken.None);
        Assert.Equal(new CommunityMember("Dana", false), nextStart.Member);
    }

    [Fact]
    public async Task SignIn_SaysWhenThePlayerRefusesInTheBrowser()
    {
        using CommunityService community = CreateService();
        _site.Refuses = true;
        CommunityException ex = await Assert.ThrowsAsync<CommunityException>(() => SignInAsync(community));
        Assert.Contains("cancelled", ex.Message, StringComparison.Ordinal);
        Assert.Null(community.Member);
    }

    [Fact]
    public async Task SignIn_StopsWhenThePlayerCancels()
    {
        using CommunityService community = CreateService();
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => community.SignInAsync(_ => cts.Cancel(), cts.Token));
    }

    [Fact]
    public async Task Callback_IgnoresIdleConnectionsAndAnswersWithAnotherState()
    {
        using var callback = new LoopbackCallback("right");
        Task<string?> waiting = callback.WaitAsync(CancellationToken.None);

        using var idle = new TcpClient();
        await idle.ConnectAsync(IPAddress.Loopback, new Uri(callback.RedirectUri).Port);
        foreach (string wrong in new[] { "?code=stolen&state=wrong", "?code=stolen", "?state=right", "" })
        {
            using HttpResponseMessage response = await Browser.GetAsync(callback.RedirectUri + wrong);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        Assert.False(waiting.IsCompleted);
        using HttpResponseMessage good = await Browser.GetAsync(callback.RedirectUri + "?code=a%2Bb&state=right");
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        Assert.Equal("a+b", await waiting);
    }

    [Fact]
    public async Task RefreshMember_SignsOutWhenTheSiteEndedTheLogin_ButNotWhenTheSiteIsBroken()
    {
        using CommunityService community = CreateService();
        await SignInAsync(community);
        Assert.True(await community.PrepareGameLoginAsync(CancellationToken.None));

        _site.Broken = true;
        await Assert.ThrowsAsync<CommunityException>(() => community.RefreshMemberAsync(CancellationToken.None));
        Assert.NotNull(community.Member);

        _site.Broken = false;
        _site.Tokens.Clear();
        await community.RefreshMemberAsync(CancellationToken.None);
        Assert.Null(community.Member);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Mods_AreListedWithoutALogin()
    {
        using CommunityService community = CreateService();
        CommunityMod mod = Assert.Single(await community.GetModsAsync(CancellationToken.None));
        Assert.Equal(new CommunityMod("Night Evac", "Evac after dark", "maps", "1.40", "Dana", "1.2", 1234, "/mods/7"), mod);
        Assert.Equal(new Uri(_site.Address, "/mods/7"), community.PageAddress(mod.Page));

        _site.Broken = true;
        await Assert.ThrowsAsync<CommunityException>(() => community.GetModsAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("//other.example/x")]
    [InlineData("/\\other.example/x")]
    [InlineData("https://other.example/x")]
    [InlineData("file:///c:/windows/system32/calc.exe")]
    [InlineData("mods/7")]
    [InlineData(null)]
    public void PageAddress_StaysOnTheSite(string? path)
    {
        using CommunityService community = CreateService();
        Assert.Equal(_site.Address.Authority, community.PageAddress(path)?.Authority ?? _site.Address.Authority);
    }

    [Fact]
    public async Task GameLogin_IsPreparedOnceAndTheSiteOnlyGetsItsHash()
    {
        SavedGameLogins gameLogins = CreateGameLogins();
        gameLogins.Save(CommunityService.GameServerHost, "someone-else", "old-token");
        using CommunityService community = CreateService();
        Assert.False(await community.PrepareGameLoginAsync(CancellationToken.None));
        await SignInAsync(community);

        Assert.True(await community.PrepareGameLoginAsync(CancellationToken.None));
        Assert.True(await community.PrepareGameLoginAsync(CancellationToken.None));
        string hash = Assert.Single(_site.GameTokenHashes);
        (string host, string name, string token) = Assert.Single(ReadGameLogins());
        Assert.Equal((CommunityService.GameServerHost, "dana_game"), (host, name));
        Assert.Equal(hash, Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token))));
        Assert.DoesNotContain(token, string.Join('\n', _site.SiteBodies), StringComparison.Ordinal);

        // The DLL deletes a login that Main refuses, and the login of a player who logs out in the game.
        gameLogins.Remove(CommunityService.GameServerHost);
        Assert.True(await community.PrepareGameLoginAsync(CancellationToken.None));
        Assert.Equal(2, _site.GameTokenHashes.Count);

        string savedToken = gameLogins.FindToken(CommunityService.GameServerHost)!;
        await community.SignOutAsync();
        Assert.Equal($"{{\"type\":\"login_revoke\",\"token\":\"{savedToken}\"}}", Assert.Single(_site.HelperMessages));
        Assert.Empty(_site.Tokens);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GameLogin_LeavesSavedLoginsAloneWhenTheSiteGivesNone(bool broken)
    {
        using CommunityService community = CreateService();
        await SignInAsync(community);
        _site.Linked = false;
        _site.Broken = broken;
        Assert.False(await community.PrepareGameLoginAsync(CancellationToken.None));

        CreateGameLogins().Save(CommunityService.GameServerHost, "typed", "own-token");
        Assert.True(await community.PrepareGameLoginAsync(CancellationToken.None));
        _site.Broken = false;
        await community.SignOutAsync();
        Assert.Empty(_site.HelperMessages);
        Assert.Equal((CommunityService.GameServerHost, "typed", "own-token"), Assert.Single(ReadGameLogins()));
    }

    [Fact]
    public void SavedGameLogins_KeepTheLayoutOfTheDll()
    {
        SavedGameLogins logins = CreateGameLogins();
        for (int i = 0; i < 9; i++)
        {
            logins.Save($"server{i}.example", $"player{i}", $"token{i}");
        }

        logins.Save("SERVER5.example", "renamed", "new");
        byte[] data = Unprotect(File.ReadAllBytes(GameLoginsPath));
        Assert.Equal(6176, data.Length);
        Assert.Equal("SERVER5.example\0", Encoding.Unicode.GetString(data, 0, 32));
        Assert.Equal("renamed\0", Encoding.Unicode.GetString(data, 512, 16));
        Assert.Equal("new\0", Encoding.ASCII.GetString(data, 640, 4));
        Assert.Equal("server8.example\0", Encoding.Unicode.GetString(data, 772, 32));
        Assert.Equal(8, ReadGameLogins().Count);
        Assert.False(logins.FindToken("server0.example") is not null);

        Assert.Throws<ArgumentException>(() => logins.Save("a.example", new string('n', 64), "t"));
        Assert.Throws<ArgumentException>(() => logins.Save("a.example", "n", new string('t', 132)));
        Assert.Throws<ArgumentException>(() => logins.Save("a.example", "n\0x", "t"));
        logins.Save("a.example", new string('n', 63), new string('t', 131));
        Assert.Equal(("a.example", new string('n', 63), new string('t', 131)), ReadGameLogins()[0]);
    }

    private string GameLoginsPath => Path.Combine(_dir, "logins.dat");

    private SavedGameLogins CreateGameLogins() => new(new ProtectedFile(GameLoginsPath, Protect, Unprotect));

    private CommunityService CreateService() =>
        new(_site.Address, _site.Address, _site.Helper, new ProtectedFile(Path.Combine(_dir, "community.dat"), Protect, Unprotect), CreateGameLogins());

    private static Task SignInAsync(CommunityService community) =>
        community.SignInAsync(
            static page => _ = Browser.GetAsync(page), new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);

    private List<(string Host, string Name, string Token)> ReadGameLogins() =>
        Unprotect(File.ReadAllBytes(GameLoginsPath)).Chunk(772)
            .Select(static e => (
                Encoding.Unicode.GetString(e, 0, 512).TrimEnd('\0'),
                Encoding.Unicode.GetString(e, 512, 128).TrimEnd('\0'),
                Encoding.ASCII.GetString(e, 640, 132).TrimEnd('\0')))
            .Where(static e => e.Item1.Length > 0)
            .ToList();

    private static byte[] Protect(byte[] data) => [0x53, .. data];

    private static byte[] Unprotect(byte[] data) =>
        data.Length > 0 && data[0] == 0x53 ? data[1..] : throw new CryptographicException("not protected");

    /// <summary>Stands in for the community site and the accounts server.</summary>
    private sealed class FakeSite : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private (string Code, string Challenge, string RedirectUri)? _login;

        public FakeSite()
        {
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            _app = builder.Build();
            _app.Urls.Add("http://127.0.0.1:0");
            _app.UseWebSockets();
            _app.Run(HandleAsync);
        }

        public Uri Address => new(_app.Urls.First());
        public Uri Helper => new UriBuilder(Address) { Scheme = "ws", Path = "/helper" }.Uri;
        public List<string> HelperMessages { get; } = [];
        public bool Linked { get; set; } = true;
        public bool Refuses { get; set; }
        public bool Broken { get; set; }
        public ConcurrentDictionary<string, bool> Tokens { get; } = new();
        public List<string> GameTokenHashes { get; } = [];
        public List<string> SiteBodies { get; } = [];

        public Task StartAsync() => _app.StartAsync();

        public ValueTask DisposeAsync() => _app.DisposeAsync();

        private async Task HandleAsync(HttpContext context)
        {
            HttpRequest request = context.Request;
            if (request.Path == "/helper")
            {
                using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
                byte[] message = new byte[1024];
                WebSocketReceiveResult received = await socket.ReceiveAsync(message, CancellationToken.None);
                HelperMessages.Add(Encoding.UTF8.GetString(message, 0, received.Count));
                await socket.SendAsync("{}"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
                return;
            }

            string body = await new StreamReader(request.Body).ReadToEndAsync();
            string bearer = request.Headers.Authorization.ToString().Replace("Bearer ", string.Empty, StringComparison.Ordinal);
            object member = new { name = "Dana", avatar = "/avatar/1", linked = Linked };
            if (request.Path != "/launcher/account")
            {
                SiteBodies.Add(body);
            }

            (int status, object? answer) = Broken ? (503, null) : $"{request.Method} {request.Path}" switch
            {
                "GET /app/login" => (303, null),
                "POST /app/token" => TakeCode(JsonDocument.Parse(body).RootElement) is { } token
                    ? (200, new { token, member })
                    : (400, (object?)new { error = "bad_code" }),
                "GET /api/mods" => (200, new
                {
                    signed = false,
                    mods = new[]
                    {
                        new
                        {
                            id = 7, title = "Night Evac", summary = "Evac after dark", category = "maps", game = "1.40",
                            author = "Dana", version_id = 9, version = "1.2", filename = "x.zip", size = 1234,
                            sha256 = "00", page = "/mods/7", download = "/mods/7/download"
                        }
                    }
                }),
                "POST /launcher/account" => GameTokenHashes.Contains(HashOf(JsonDocument.Parse(body).RootElement.GetProperty("token").GetString()!))
                    ? (200, new { account = "dana_game" })
                    : (404, null),
                _ when !Tokens.ContainsKey(bearer) => (401, null),
                "GET /app/me" => (200, new { member }),
                "POST /app/logout" => (Tokens.TryRemove(bearer, out _) ? 200 : 500, new { ok = true }),
                "POST /app/play" => Linked ? SaveHash(JsonDocument.Parse(body).RootElement) : (409, new { error = "not_linked" }),
                _ => (404, null)
            };
            context.Response.StatusCode = status;
            if (status == 303)
            {
                IQueryCollection query = request.Query;
                Assert.Equal("S256", query["code_challenge_method"]);
                _login = ("one-time", query["code_challenge"]!, query["redirect_uri"]!);
                context.Response.Headers.Location =
                    $"{query["redirect_uri"]}?{(Refuses ? "error=access_denied" : "code=one-time")}&state={HttpUtility.UrlEncode(query["state"])}";
            }
            else if (answer is not null)
            {
                await context.Response.WriteAsJsonAsync(answer);
            }
        }

        private (int, object?) SaveHash(JsonElement body)
        {
            GameTokenHashes.Add(body.GetProperty("token_hash").GetString()!);
            return (200, new { ok = true });
        }

        private string? TakeCode(JsonElement body)
        {
            (string Code, string Challenge, string RedirectUri)? login = _login;
            _login = null;
            string challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(body.GetProperty("code_verifier").GetString()!)))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (login != (body.GetProperty("code").GetString()!, challenge, body.GetProperty("redirect_uri").GetString()!))
            {
                return null;
            }

            string token = Guid.NewGuid().ToString("N");
            Tokens[token] = true;
            return token;
        }

        private static string HashOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
    }
}
