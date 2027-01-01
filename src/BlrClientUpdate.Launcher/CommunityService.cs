using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>A failed request to the community site. The message is for the player.</summary>
public sealed class CommunityException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <param name="Name">Display name on the site. Never the name of the game account.</param>
/// <param name="Linked">Whether a game account is linked on the site.</param>
public sealed record CommunityMember(string Name, bool Linked);

/// <param name="Game">The game version that the mod is for, such as <c>1.40</c>.</param>
/// <param name="Page">Path of the mod's page on the site.</param>
/// <param name="ModId">The id of the mod on the list of the game server, or null before it is released there.</param>
public sealed record CommunityMod(
    string Title, string Summary, string Category, string Game, string Author, string Version, long Size, string Page,
    [property: JsonPropertyName("mod_id")] string? ModId = null);

/// <summary>
/// The community site: login through the player's browser, the mods list, and the pass that lets the game log in by itself.
/// </summary>
public sealed class CommunityService : IDisposable
{
    /// <summary>The only game server whose accounts can be linked on the site.</summary>
    public const string GameServerHost = "au-main.blr-au.com";

    /// <summary>Whether the accounts of the community site are the ones of this Main Server.</summary>
    public static bool IsGameServer(string serverTarget) =>
        GameLauncher.SplitHostPort(serverTarget).Host.Equals(GameServerHost, StringComparison.OrdinalIgnoreCase);

    private const int MaxResponseBytes = 4 * 1024 * 1024;

    private static readonly TimeSpan SignOutTimeout = TimeSpan.FromSeconds(5);
    private static readonly Uri DefaultSite = new("https://blrc-mods.blr-au.com");
    private static readonly Uri DefaultAccounts = new("https://accounts.blr-au.com");
    private static readonly Uri DefaultGameHelper = new($"wss://{GameServerHost}/helper");

    private readonly HttpClient _http;
    private readonly Uri _site;
    private readonly Uri _accounts;
    private readonly Uri _gameHelper;
    private readonly ProtectedFile _sessionFile;
    private readonly SavedGameLogins _gameLogins;
    private readonly object _sessionGate = new();
    private Session? _session;

    public CommunityService(
        Uri? site = null,
        Uri? accounts = null,
        Uri? gameHelper = null,
        ProtectedFile? sessionFile = null,
        SavedGameLogins? gameLogins = null)
    {
        _site = site ?? DefaultSite;
        _accounts = accounts ?? DefaultAccounts;
        _gameHelper = gameHelper ?? DefaultGameHelper;
        _sessionFile = sessionFile ?? new ProtectedFile(ProtectedFile.SharedPath("community.dat"));
        _gameLogins = gameLogins ?? SavedGameLogins.CreateDefault();

        // A redirect could send the login to another server.
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = MaxResponseBytes
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(BlrConstants.UserAgent);
        _session = ReadSession();
    }

    /// <summary>The signed-in member as last seen, or <see langword="null"/>.</summary>
    public CommunityMember? Member => _session?.Member;

    public Uri AccountPage => new(_site, "/account");

    public void Dispose() => _http.Dispose();

    /// <summary>Opens the login page in the browser and waits for the player.</summary>
    public async Task SignInAsync(Action<Uri> openBrowser, CancellationToken ct)
    {
        string verifier = RandomText();
        string state = RandomText();
        string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var callback = new LoopbackCallback(state);
        openBrowser(new Uri(_site,
            $"/app/login?code_challenge={challenge}&code_challenge_method=S256&state={state}" +
            $"&redirect_uri={Uri.EscapeDataString(callback.RedirectUri)}"));

        string code = await callback.WaitAsync(ct).ConfigureAwait(false)
            ?? throw new CommunityException("The login was cancelled in the browser.");
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Post, new Uri(_site, "/app/token"),
            new { code, code_verifier = verifier, redirect_uri = callback.RedirectUri }, token: null, ct).ConfigureAwait(false);
        Session session = await ReadAsync<Session>(response, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(session.Token) || string.IsNullOrEmpty(session.Member?.Name))
        {
            throw new CommunityException("The site sent an answer that this launcher can't read.");
        }

        SaveSession(session);
    }

    /// <summary>Asks the site who is signed in. Signs out here when the site has ended the login.</summary>
    public async Task RefreshMemberAsync(CancellationToken ct)
    {
        if (_session is not { } session)
        {
            return;
        }

        using HttpResponseMessage response =
            await SendAsync(HttpMethod.Get, new Uri(_site, "/app/me"), null, session.Token, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            ForgetSession();
            return;
        }

        MemberAnswer answer = await ReadAsync<MemberAnswer>(response, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(answer.Member?.Name) && answer.Member != session.Member)
        {
            UpdateSession(session, current => current with { Member = answer.Member });
        }
    }

    /// <summary>Signs out here, and on the site and the game server when they can be reached.</summary>
    public async Task SignOutAsync()
    {
        Session? session = _session;
        string? gameToken = session?.GameLoginSaved == true ? _gameLogins.FindToken(GameServerHost) : null;
        ForgetSession();

        // The tokens are gone from this PC, so these only end them before they run out.
        using var timeout = new CancellationTokenSource(SignOutTimeout);
        await Task.WhenAll(EndSiteLoginAsync(session?.Token, timeout.Token), EndGameLoginAsync(gameToken, timeout.Token))
            .ConfigureAwait(false);
    }

    private async Task EndSiteLoginAsync(string? token, CancellationToken ct)
    {
        if (token is null)
        {
            return;
        }

        try
        {
            using HttpResponseMessage response =
                await SendAsync(HttpMethod.Post, new Uri(_site, "/app/logout"), new { }, token, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CommunityException or OperationCanceledException)
        {
        }
    }

    private async Task EndGameLoginAsync(string? token, CancellationToken ct)
    {
        if (token is null)
        {
            return;
        }

        try
        {
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(_gameHelper, ct).ConfigureAwait(false);
            byte[] message = JsonSerializer.SerializeToUtf8Bytes(new { type = "login_revoke", token }, ProtocolJson.Options);
            await socket.SendAsync(message, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            await socket.ReceiveAsync(new byte[1024], ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
        }
    }

    /// <summary>Returns the approved mods. Works without a login.</summary>
    public async Task<IReadOnlyList<CommunityMod>> GetModsAsync(CancellationToken ct)
    {
        using HttpResponseMessage response =
            await SendAsync(HttpMethod.Get, new Uri(_site, "/api/mods"), null, null, ct).ConfigureAwait(false);
        return (await ReadAsync<ModsAnswer>(response, ct).ConfigureAwait(false)).Mods
            ?? throw new CommunityException("The site sent an answer that this launcher can't read.");
    }

    /// <summary>Returns the address of a page on the site, or <see langword="null"/> when the path leads elsewhere.</summary>
    public Uri? PageAddress(string? path) =>
        path is not null && path.StartsWith('/') && Uri.TryCreate(_site, path, out Uri? page) &&
        page.Scheme == _site.Scheme && page.Authority == _site.Authority
            ? page
            : null;

    /// <summary>
    /// Makes sure that the game has a saved login for <see cref="GameServerHost"/>, so it can log in by itself.
    /// Returns <see langword="false"/> when the player has to log in on the login screen. Never stops the game from starting.
    /// </summary>
    public async Task<bool> PrepareGameLoginAsync(CancellationToken ct)
    {
        if (_session is not { } session)
        {
            return false;
        }

        bool hasLogin = _gameLogins.FindToken(GameServerHost) is not null;
        try
        {
            // The first game start after a sign-in replaces the login of whoever played here before.
            return (hasLogin && session.GameLoginSaved) ||
                await SaveGameLoginAsync(session, ct).ConfigureAwait(false) ||
                hasLogin;
        }
        catch (Exception ex) when (ex is CommunityException or OperationCanceledException or IOException
            or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            return hasLogin;
        }
    }

    private async Task<bool> SaveGameLoginAsync(Session session, CancellationToken ct)
    {
        // The site only gets the hash, so it can't log in to the game. The account name goes from the accounts server
        // straight to this PC, so the site never sees it.
        string gameToken = RandomText();
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(gameToken)));
        using HttpResponseMessage allowed = await SendAsync(
            HttpMethod.Post, new Uri(_site, "/app/play"), new { token_hash = hash }, session.Token, ct).ConfigureAwait(false);
        if (!allowed.IsSuccessStatusCode)
        {
            return false;
        }

        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Post, new Uri(_accounts, "/launcher/account"), new { token = gameToken }, null, ct).ConfigureAwait(false);
        string? account = (await ReadAsync<AccountAnswer>(response, ct).ConfigureAwait(false)).Account;
        if (string.IsNullOrEmpty(account))
        {
            return false;
        }

        _gameLogins.Save(GameServerHost, account, gameToken);
        UpdateSession(session, static current => current with { GameLoginSaved = true });
        return true;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, Uri address, object? body, string? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, address);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: ProtocolJson.Options);
        }

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        try
        {
            return await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new CommunityException("The community site can't be reached right now.", ex);
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new CommunityException(response.StatusCode == HttpStatusCode.TooManyRequests
                ? "Too many tries. Wait a few minutes, then try again."
                : $"The community site refused this (error {(int)response.StatusCode}). Try again later.");
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(ProtocolJson.Options, ct).ConfigureAwait(false)
                ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new CommunityException("The site sent an answer that this launcher can't read.", ex);
        }
    }

    private Session? ReadSession()
    {
        try
        {
            Session? session = _sessionFile.Read() is { } data ? JsonSerializer.Deserialize<Session>(data, ProtocolJson.Options) : null;
            return string.IsNullOrEmpty(session?.Token) || string.IsNullOrEmpty(session.Member?.Name) ? null : session;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void SaveSession(Session session)
    {
        lock (_sessionGate)
        {
            _session = session;
            try
            {
                _sessionFile.Write(JsonSerializer.SerializeToUtf8Bytes(session, ProtocolJson.Options));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                // The player stays signed in until the launcher closes.
            }
        }
    }

    /// <summary>Changes the session, unless the player signed out while the site answered.</summary>
    private void UpdateSession(Session asked, Func<Session, Session> change)
    {
        lock (_sessionGate)
        {
            if (_session is { } current && current.Token == asked.Token)
            {
                SaveSession(change(current));
            }
        }
    }

    private void ForgetSession()
    {
        lock (_sessionGate)
        {
            bool gameLoginSaved = _session?.GameLoginSaved == true;
            _session = null;
            try
            {
                _sessionFile.Delete();
                if (gameLoginSaved)
                {
                    _gameLogins.Remove(GameServerHost);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                throw new CommunityException($"The saved login could not be deleted: {ex.Message}", ex);
            }
        }
    }

    private static string RandomText() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <param name="GameLoginSaved">Whether this sign-in has given the game its saved login.</param>
    private sealed record Session(string Token, CommunityMember Member, bool GameLoginSaved = false);

    private sealed record MemberAnswer(CommunityMember? Member);

    private sealed record ModsAnswer(IReadOnlyList<CommunityMod>? Mods);

    private sealed record AccountAnswer(string? Account);
}
