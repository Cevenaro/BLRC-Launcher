using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BlrClientUpdate.P2P;

public sealed record HostMatchConfig
{
    public int MatchId { get; init; }
    public string Guid { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string Title { get; init; } = "Player Match";
    public string Map { get; init; } = string.Empty;
    public string GameClass { get; init; } = string.Empty;
    public int MapIndex { get; init; }
    public int GameIndex { get; init; }
    public List<string> Maps { get; init; } = [];
    public List<string> Mods { get; init; } = [];
    public List<string> Modes { get; init; } = [];
    public bool RandomMap { get; init; }
    public bool RandomMode { get; init; }
    public int Bots { get; init; }
    public int TimeLimit { get; init; }
    public int GoalScore { get; init; }
    public string Password { get; init; } = string.Empty;
    public string Playlist { get; init; } = string.Empty;
    public int MaxPlayers { get; init; } = 16;
    public int MaxSpectators { get; init; }
    public Dictionary<string, string> Advertised { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Hidden { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public int ListenPort { get; init; }
    public string BrowserHost { get; init; } = string.Empty;
}

public sealed record RuleUpdateRequest
{
    public int Req { get; init; }
    public int MatchId { get; init; }
    public string Url { get; init; } = string.Empty;
    public Dictionary<string, string> Advertised { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Hidden { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Maps { get; init; } = [];
    public List<string> Mods { get; init; } = [];
    public List<string> Modes { get; init; } = [];
    public bool RandomMap { get; init; }
    public bool RandomMode { get; init; }
    public bool Restart { get; init; }
}

public sealed record RuleUpdateResult(bool Ok, int Port, string Error);

public sealed record PlayerSnapshot(
    int PlayerId,
    int UserId,
    string Name,
    int Team,
    int Kills,
    int Deaths,
    int Assists,
    int Score,
    bool IsBot,
    bool IsSpectator,
    bool IsInactive);

public sealed record MatchSnapshot(
    string Map,
    string Game,
    bool Listening,
    bool MatchOver,
    int Elapsed,
    int Remaining,
    int? MenuTime,
    int GameStatus,
    bool GameStatusKnown,
    string GameFlow,
    string Level,
    IReadOnlyList<PlayerSnapshot> Players)
{
    public IReadOnlyList<PlayerSnapshot> Humans =>
        Players.Where(static p => !p.IsBot && !p.IsInactive).ToList();
}

/// <summary>
/// Manages one headless <c>BLR.exe</c> v1.40 dedicated server process: boot sequence, full server options
/// activation via <c>RegisterServer</c>/<c>UpdateCacheFromGameSettingsForInitGame</c>, live rule updates via
/// <c>UpdateFromURL</c> + <c>OnServerRulesUpdated</c>, clean restart for init-only changes, and <c>FoxEntry</c>
/// map/mode rotation watching.
/// </summary>
public sealed class HeadlessServerHost : IAsyncDisposable
{
    private const int PriLimit = 512;
    private const int BanListPropertyId = 268435606;
    private const int MutatorSettingPropertyId = 268435601;

    public const string HeadlessLaunchArgs = "?user=gameserver?password=shim -Region=0 -unattended -nosplash";

    /// <summary>
    /// Keys that <c>FoxGame.UpdateCacheFromGameSettingsForInitGame</c> reads only at match initialization
    /// and therefore require a clean headless restart when modified.
    /// </summary>
    public static IReadOnlySet<string> InitOnlyRuleKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "MaxPlayers",
        "SCP",
        "GSM",
        "NumRounds",
        "TimeLimit",
        "TST",
        "PST",
        "RTS"
    };

    private static readonly int[] CandidateUdpPorts =
        [7777, .. Enumerable.Range(7778, 10), .. Enumerable.Range(7800, 11)];

    private readonly string _exePath;
    private readonly string _shimHost;
    private readonly string _layoutCachePath;
    private readonly Action<string>? _log;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<HostedMods>>? _openMods;

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private volatile bool _cancelled;

    private Win32Process? _proc;
    private BlrEnginePatcher? _engine;
    private Ue3Objects? _objects;
    private Ue3Layout? _layout;

    private readonly Dictionary<string, uint> _classCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _providerCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, int> _profileTries = [];

    private HostMatchConfig _config;
    private HostedMods _mods = HostedMods.None;
    private int _mapCursor;
    private int _modeCursor;
    private CancellationTokenSource? _watchCts;
    private Task? _watchTask;

    public HeadlessServerHost(
        string exePath,
        string shimHost,
        HostMatchConfig config,
        string? layoutCachePath = null,
        Action<string>? log = null,
        Func<IReadOnlyList<string>, CancellationToken, Task<HostedMods>>? openMods = null)
    {
        _openMods = openMods;
        _exePath = Path.GetFullPath(exePath);
        _shimHost = shimHost;
        _config = config;
        _layoutCachePath = layoutCachePath ?? GetDefaultLayoutCachePath();
        _log = log;
    }

    public int Port { get; private set; }

    public int Pid => _proc?.Pid ?? 0;

    public HostMatchConfig Config => _config;

    public bool IsAlive => _proc is not null && _proc.IsAlive();

    public static string GetDefaultLayoutCachePath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "BLRC", "p2p", "layout.json");
    }

    public static bool RequiresRestartForRuleChange(
        IReadOnlyDictionary<string, string> previousRules,
        IReadOnlyDictionary<string, string> updatedRules,
        bool explicitRestart)
    {
        if (explicitRestart)
        {
            return true;
        }

        foreach (string key in InitOnlyRuleKeys)
        {
            previousRules.TryGetValue(key, out string? oldVal);
            updatedRules.TryGetValue(key, out string? newVal);
            string normOld = (oldVal ?? string.Empty).Trim();
            string normNew = (newVal ?? string.Empty).Trim();
            if (!string.Equals(normOld, normNew, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string ExtractOptionsFromUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        int q = url.IndexOf('?');
        return q >= 0 ? url[q..] : url;
    }

    public static int FindFreeUdpPort(string host = "127.0.0.1", int? preferredPort = null)
    {
        IEnumerable<int> candidates = preferredPort is > 0
            ? CandidateUdpPorts.Prepend(preferredPort.Value).Distinct()
            : CandidateUdpPorts;

        IPAddress ip = IPAddress.Parse(host);
        foreach (int port in candidates)
        {
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                sock.Bind(new IPEndPoint(ip, port));
                return port;
            }
            catch (SocketException)
            {
                // Try next port.
            }
        }

        throw new IOException("No free localhost UDP port available for headless BLR.exe.");
    }

    public async Task<int> BootAsync(TimeSpan? timeout = null, int? preferredPort = null, CancellationToken cancellationToken = default)
    {
        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(60);
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _cancelled = false;
            _mods = await OpenModsAsync(_config.Mods, cancellationToken).ConfigureAwait(false);
            return await Task.Run(() => BootBlocking(effectiveTimeout, preferredPort, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task<HostedMods> OpenModsAsync(IReadOnlyList<string> ids, CancellationToken ct)
        => ids.Count == 0 ? HostedMods.None
            : _openMods is null ? throw new InvalidOperationException("This launcher cannot host map mods.")
            : await _openMods(ids, ct).ConfigureAwait(false);

    private int BootBlocking(TimeSpan timeout, int? preferredPort, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        int chosenPort = FindFreeUdpPort("127.0.0.1", preferredPort);
        Port = chosenPort;
        _classCache.Clear();
        _providerCache.Clear();
        _profileTries.Clear();

        string workingDir = Path.GetDirectoryName(_exePath)
            ?? throw new InvalidOperationException("Cannot resolve BLR.exe directory.");

        CancellationTokenSource? bootHideCts = null;
        Task? bootHideTask = null;
        try
        {
            CheckBoot(deadline, "launch", ct);
            _proc = Win32Process.LaunchSuspended(_exePath, HeadlessLaunchArgs, workingDir, hidden: true);
            _engine = new BlrEnginePatcher(_proc, () => _cancelled || ct.IsCancellationRequested);

            CheckBoot(deadline, "patching", ct);
            _engine.ApplyPatches(_shimHost);

            CheckBoot(deadline, "hook", ct);
            _engine.InstallHook(tickRate: 30);

            CheckBoot(deadline, "resume", ct);
            bootHideCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            int targetPid = _proc.Pid;
            CancellationToken hideToken = bootHideCts.Token;
            bootHideTask = Task.Run(async () =>
            {
                try
                {
                    while (!hideToken.IsCancellationRequested)
                    {
                        Win32Process.HideAllWindows(targetPid);
                        await Task.Delay(25, hideToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Boot completed or cancelled.
                }
                catch
                {
                    // Best-effort window suppression.
                }
            }, hideToken);

            _proc.Resume();

            while (!(_engine.GetGEngine() != 0 && _engine.GetTicks() >= 30))
            {
                CheckBoot(deadline, "engine start", ct);
                Thread.Sleep(200);
            }

            _objects = new Ue3Objects(_proc);
            _layout = Ue3Layout.Resolve(_proc, _layoutCachePath);

            bool osCdoCleared = ClearOnslaughtTournamentDefault();
            _engine.RefreshDlc(_layout.GetFunctionName("RefreshDLC"));
            RefreshDlcUnlockables();
            CheckBoot(deadline, "DLC", ct);
            LoadMods();

            _engine.MarkDedicated();
            _engine.Exec($"open {_config.Url}");

            string targetWorld = _config.Url.Split('?')[0].ToLowerInvariant();
            while (!string.Equals(_objects.GetOuterName(_engine.GetGWorld()), targetWorld, StringComparison.OrdinalIgnoreCase) ||
                   _engine.GetWorldInfo() == 0)
            {
                CheckBoot(deadline, "map load", ct);
                Thread.Sleep(200);
            }

            _engine.MarkServer();
            Thread.Sleep(1000);
            bool loggedIn = LoginMain();
            _log?.Invoke($"Headless server LoginMain({_shimHost}) => {loggedIn}");
            Relisten();

            if (_engine.GetNetDriver() == 0)
            {
                throw new InvalidOperationException("NetDriver missing after Listen().");
            }

            if (!osCdoCleared)
            {
                ClearOnslaughtTournamentDefault();
            }
            ClearWorldTournamentMode();

            // Activate full FoxGameSettingsCommon options now that NetMode == NM_DedicatedServer.
            ActivateServerOptions();

            // Enter FoxEntry intermission if still GameStatus == 0 and steer initial rotation.
            EnterEntryFlowAndSteerInitial();

            // Final synchronous pass after intermission starts so no top-level window remains visible or taskbar-eligible.
            _proc.HideAllWindows();

            return Port;
        }
        catch
        {
            TerminateProcessOnly();
            throw;
        }
        finally
        {
            if (bootHideCts is not null)
            {
                try { bootHideCts.Cancel(); } catch { /* ignore */ }
                if (bootHideTask is not null)
                {
                    try { bootHideTask.Wait(TimeSpan.FromSeconds(1)); } catch { /* ignore */ }
                }
                bootHideCts.Dispose();
            }
        }
    }

    private void LoadMods()
    {
        if (_mods.Mods.Count == 0)
        {
            return;
        }

        foreach (HostedMod mod in _mods.Mods)
        {
            _engine!.InstallMod(mod.Mod.Id, mod.Folder, [.. mod.Mod.Files.Select(f => Path.Combine(mod.Folder, f.Path))]);
        }

        // The game fills its map list one time at the start.
        uint store = 0;
        uint mapClass = 0;
        foreach (uint obj in _objects!.GetAll())
        {
            string name = _objects.GetName(obj);
            if (name == "FoxDataProvider_MapInfo" && _objects.GetClassName(obj) == "Class")
            {
                mapClass = obj;
            }
            else if (_objects.GetClassName(obj) == "FoxDataStore_MenuItems" && !name.StartsWith("Default__", StringComparison.Ordinal))
            {
                store = obj;
            }
        }

        int function = ResolveFunction("GetAllResourceDataProviders");
        int? providers = _layout!.Off("FoxDataStore_MenuItems", "MapProviders");
        if (store == 0 || mapClass == 0 || function == 0 || providers is null)
        {
            throw new InvalidOperationException("The map list of the game was not found.");
        }

        byte[] parms = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(parms, mapClass);
        byte[] list = _engine!.CallOnObject(store, function, parms);
        _proc!.Write(store + (uint)providers.Value, list.AsSpan(4, 12).ToArray());
    }

    private MapInfo? FindMap(string name)
        => Catalog.FindMap(name) ?? _mods.Maps.FirstOrDefault(m =>
            name.Equals(m.Package, StringComparison.OrdinalIgnoreCase) || name.Equals(m.Provider, StringComparison.OrdinalIgnoreCase));

    private void ActivateServerOptions()
    {
        if (_engine is null || _layout is null)
        {
            return;
        }

        int? gameOff = _layout.Off("WorldInfo", "Game");
        if (gameOff is null)
        {
            return;
        }

        _engine.MarkDedicated();

        CallOptionalGameFunc("RegisterServer", gameOff.Value);
        CallOptionalGameFunc("UpdateCacheFromGameSettingsForInitGame", gameOff.Value);
        CallOptionalGameFunc("InitializeSpawnTickets", gameOff.Value);
        CallOptionalGameFunc("CheckBotCount", gameOff.Value);
    }

    private void CallOptionalGameFunc(string funcName, int gameOffset, byte[]? parms = null)
    {
        if (_engine is null || _layout is null || _objects is null)
        {
            return;
        }

        if (!_layout.TryGetFunctionName(funcName, out int fnIdx) || fnIdx == 0)
        {
            var found = _objects.Names.Find([funcName]);
            if (!found.TryGetValue(funcName, out fnIdx) || fnIdx == 0)
            {
                _log?.Invoke($"Optional FoxGame function '{funcName}' not found in GNames.");
                return;
            }
        }

        try
        {
            _engine.CallOnGame(fnIdx, gameOffset, parms);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"FoxGame.{funcName} failed: {ex.Message}");
        }
    }

    private void EnterEntryFlowAndSteerInitial()
    {
        if (_engine is null || _layout is null || _objects is null)
        {
            return;
        }

        _engine.MarkDedicated();
        MatchSnapshot snap;
        try
        {
            snap = TakeSnapshotInternal();
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Snapshot after listen failed: {ex.Message}");
            return;
        }

        if (snap.Map.Equals(Catalog.EntryMap, StringComparison.OrdinalIgnoreCase) &&
            snap.GameStatusKnown &&
            snap.GameStatus == 0)
        {
            int? griOff = _layout.Off("WorldInfo", "GRI");
            int launchIdx = _layout.GetFunctionName("LaunchIntermission");
            if (launchIdx == 0)
            {
                _objects.Names.Find(["LaunchIntermission"]).TryGetValue("LaunchIntermission", out launchIdx);
            }

            if (griOff is not null && launchIdx != 0)
            {
                _engine.CallOnWorldField(griOff.Value, launchIdx);
            }
        }

        SteerCurrentRotation();
    }

    public async Task<RuleUpdateResult> ApplyRulesAsync(RuleUpdateRequest update, CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Dictionary<string, string> oldMerged = MergeRules(_config.Advertised, _config.Hidden);
            Dictionary<string, string> newMerged = MergeRules(update.Advertised, update.Hidden);

            bool needsRestart = RequiresRestartForRuleChange(oldMerged, newMerged, update.Restart);

            HostedMods mods = needsRestart ? await OpenModsAsync(update.Mods, cancellationToken).ConfigureAwait(false) : HostedMods.None;

            string updatedTitle = update.Advertised.TryGetValue("ServerName", out string? newTitle) && !string.IsNullOrWhiteSpace(newTitle)
                ? newTitle.Trim()
                : _config.Title;
            int updatedMaxPlayers = update.Advertised.TryGetValue("MaxPlayers", out string? newMaxStr) &&
                                    int.TryParse(newMaxStr, out int parsedMax) && parsedMax > 0
                ? parsedMax
                : _config.MaxPlayers;

            _config = _config with
            {
                Url = !string.IsNullOrWhiteSpace(update.Url) ? update.Url : _config.Url,
                Title = updatedTitle,
                MaxPlayers = updatedMaxPlayers,
                Advertised = new Dictionary<string, string>(update.Advertised, StringComparer.OrdinalIgnoreCase),
                Hidden = new Dictionary<string, string>(update.Hidden, StringComparer.OrdinalIgnoreCase),
                Maps = update.Maps.Count > 0 ? [.. update.Maps] : _config.Maps,
                Modes = update.Modes.Count > 0 ? [.. update.Modes] : _config.Modes,
                RandomMap = update.RandomMap,
                RandomMode = update.RandomMode
            };
            _mapCursor = 0;
            _modeCursor = 0;

            if (needsRestart)
            {
                int previousPort = Port;
                TerminateProcessOnly();
                _mods = mods;
                int boundPort = await Task.Run(
                    () => BootBlocking(TimeSpan.FromSeconds(60), previousPort, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                return new RuleUpdateResult(true, boundPort, string.Empty);
            }

            await Task.Run(() => ApplyLiveRulesBlocking(oldMerged, newMerged), cancellationToken).ConfigureAwait(false);
            return new RuleUpdateResult(true, Port, string.Empty);
        }
        catch (Exception ex)
        {
            return new RuleUpdateResult(false, Port, ex.Message);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private void ApplyLiveRulesBlocking(
        Dictionary<string, string> oldMerged,
        Dictionary<string, string> newMerged)
    {
        if (_proc is null || _engine is null || _layout is null || _objects is null || !_proc.IsAlive())
        {
            throw new InvalidOperationException("Headless server is not running.");
        }

        int? gameOff = _layout.Off("WorldInfo", "Game");
        uint wi = _engine.GetWorldInfo();
        if (gameOff is null || wi == 0)
        {
            throw new InvalidOperationException("WorldInfo.Game unavailable.");
        }

        uint gamePtr = _proc.ReadU32(wi + (uint)gameOff.Value);
        if (gamePtr == 0)
        {
            throw new InvalidOperationException("FoxGame pointer is null.");
        }

        // 1. Obtain FoxGameSettingsCommon* via FoxGame.GetGameSettings()
        int getSettingsFn = ResolveFunction("GetGameSettings");
        uint gameSettingsPtr = 0;
        if (getSettingsFn != 0)
        {
            byte[] ret = _engine.CallOnObject(gamePtr, getSettingsFn, new byte[4]);
            if (ret.Length >= 4)
            {
                gameSettingsPtr = BinaryPrimitives.ReadUInt32LittleEndian(ret);
            }
        }

        // 2. Call GameSettings.UpdateFromURL(options, gamePtr)
        if (gameSettingsPtr != 0)
        {
            int updateUrlFn = ResolveFunction("UpdateFromURL");
            if (updateUrlFn != 0)
            {
                string options = ExtractOptionsFromUrl(_config.Url);
                byte[] utf16 = Encoding.Unicode.GetBytes(options + "\0");
                uint stringAt = _engine.BaseAddress + BlrEnginePatcher.JobDataOffset + 0x20;
                byte[] data = new byte[0x20 + utf16.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x00, 4), stringAt);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x04, 4), options.Length + 1);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x08, 4), options.Length + 1);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x0C, 4), gamePtr);
                Buffer.BlockCopy(utf16, 0, data, 0x20, utf16.Length);
                _engine.CallOnObject(gameSettingsPtr, updateUrlFn, data);
            }
        }

        // 3. Call FoxGame.OnServerRulesUpdated(UpdatedSettingIds)
        var updatedIds = new List<int>();
        oldMerged.TryGetValue("Ban", out string? oldBan);
        newMerged.TryGetValue("Ban", out string? newBan);
        if (!string.Equals(oldBan ?? string.Empty, newBan ?? string.Empty, StringComparison.Ordinal))
        {
            updatedIds.Add(BanListPropertyId);
        }
        updatedIds.Add(MutatorSettingPropertyId);

        int rulesUpdatedFn = ResolveFunction("OnServerRulesUpdated");
        if (rulesUpdatedFn != 0)
        {
            byte[] data = new byte[0x20 + updatedIds.Count * 4];
            if (updatedIds.Count > 0)
            {
                uint arrPtr = _engine.BaseAddress + BlrEnginePatcher.JobDataOffset + 0x20;
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x00, 4), arrPtr);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x04, 4), updatedIds.Count);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x08, 4), updatedIds.Count);
                for (int i = 0; i < updatedIds.Count; i++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x20 + i * 4, 4), updatedIds[i]);
                }
            }

            _engine.CallOnObject(gamePtr, rulesUpdatedFn, data);
        }
        else
        {
            // Fallback: update mid-match cache directly.
            CallOptionalGameFunc("UpdateCacheFromGameSettingsMidMatch", gameOff.Value);
        }

        // 4. Refresh bot count and rotation immediately.
        CallOptionalGameFunc("CheckBotCount", gameOff.Value);
        SteerCurrentRotation();
    }

    public void StartWatch(
        Func<int, int, string, Task> onPlayerEvent,
        Func<int, string, string, int, int, Task> onMatchStatus,
        Func<int, MatchSnapshot, Task>? onMatchReport = null)
    {
        _watchCts?.Cancel();
        _watchCts?.Dispose();
        _watchCts = new CancellationTokenSource();
        CancellationToken ct = _watchCts.Token;
        _watchTask = Task.Run(() => WatchLoopAsync(onPlayerEvent, onMatchStatus, onMatchReport, ct), ct);
    }

    private async Task WatchLoopAsync(
        Func<int, int, string, Task> onPlayerEvent,
        Func<int, string, string, int, int, Task> onMatchStatus,
        Func<int, MatchSnapshot, Task>? onMatchReport,
        CancellationToken ct)
    {
        var seenUsers = new HashSet<int>();
        MatchSnapshot? lastSnap = null;
        int lastGameStatus = -1;
        string lastReportedMap = string.Empty;
        string lastReportedMode = string.Empty;
        int lastReportedStatus = -1;
        DateTime lastStatusSent = DateTime.MinValue;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!IsAlive)
                {
                    // Wait briefly in case a rule-change restart is in progress.
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    if (!IsAlive && _lifecycleGate.CurrentCount > 0)
                    {
                        break;
                    }
                    continue;
                }

                MatchSnapshot? snap = null;
                if (await _lifecycleGate.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    try
                    {
                        if (IsAlive)
                        {
                            _proc?.HideAllWindows();
                            snap = TakeSnapshotStrict();
                            HandleTickMaintenance(snap, ref lastGameStatus);
                        }
                    }
                    catch
                    {
                        // Transient read failure while map is transitioning.
                    }
                    finally
                    {
                        _lifecycleGate.Release();
                    }
                }

                if (snap is not null)
                {
                    lastSnap = snap;
                    var currentHumans = snap.Humans
                        .Where(static p => p.UserId > 0)
                        .GroupBy(static p => p.UserId)
                        .ToDictionary(static g => g.Key, static g => g.First());

                    foreach ((int uid, PlayerSnapshot player) in currentHumans)
                    {
                        if (seenUsers.Add(uid))
                        {
                            await SafeInvoke(() => onPlayerEvent(_config.MatchId, uid, "joined")).ConfigureAwait(false);
                        }

                        _profileTries.TryGetValue(uid, out int tries);
                        if (tries < 3)
                        {
                            _profileTries[uid] = tries + 1;
                            if (await _lifecycleGate.WaitAsync(0, ct).ConfigureAwait(false))
                            {
                                try
                                {
                                    if (IsAlive)
                                    {
                                        ReadBasicProfileForPlayer(player.PlayerId);
                                    }
                                }
                                catch
                                {
                                    // Will retry up to 3 times.
                                }
                                finally
                                {
                                    _lifecycleGate.Release();
                                }
                            }
                        }
                    }

                    foreach (int leftUid in seenUsers.Where(uid => !currentHumans.ContainsKey(uid)).OrderBy(static x => x).ToList())
                    {
                        seenUsers.Remove(leftUid);
                        _profileTries.Remove(leftUid);
                        await SafeInvoke(() => onPlayerEvent(_config.MatchId, leftUid, "left")).ConfigureAwait(false);
                    }

                    string activeMap = !string.IsNullOrEmpty(snap.Level) ? snap.Level : snap.Map;
                    if (activeMap.Equals(Catalog.EntryMap, StringComparison.OrdinalIgnoreCase))
                    {
                        (string curMap, _, _) = GetCurrentRotationTarget();
                        if (!string.IsNullOrEmpty(curMap))
                        {
                            activeMap = curMap;
                        }
                    }

                    string activeMode = Catalog.FindMode(snap.Game)?.Abbreviation ?? snap.Game;
                    int remaining = snap.Remaining > 0 ? snap.Remaining : (snap.MenuTime ?? 0);
                    DateTime now = DateTime.UtcNow;

                    if (activeMap != lastReportedMap ||
                        activeMode != lastReportedMode ||
                        snap.GameStatus != lastReportedStatus ||
                        (now - lastStatusSent) >= TimeSpan.FromSeconds(5))
                    {
                        lastReportedMap = activeMap;
                        lastReportedMode = activeMode;
                        lastReportedStatus = snap.GameStatus;
                        lastStatusSent = now;
                        await SafeInvoke(() => onMatchStatus(_config.MatchId, activeMap, activeMode, snap.GameStatus, remaining))
                            .ConfigureAwait(false);
                    }
                }

                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop.
        }
        finally
        {
            if (lastSnap is not null && onMatchReport is not null)
            {
                await SafeInvoke(() => onMatchReport(_config.MatchId, lastSnap)).ConfigureAwait(false);
            }
        }
    }

    private void HandleTickMaintenance(MatchSnapshot snap, ref int lastGameStatus)
    {
        if (!snap.Listening && snap.Map.Length > 0)
        {
            try
            {
                Relisten();
            }
            catch
            {
                // Will retry on next poll.
            }
        }

        if (snap.GameStatusKnown)
        {
            if (snap.GameStatus == 1 && (lastGameStatus == 3 || lastGameStatus == 4))
            {
                AdvanceRotation();
            }

            if (snap.GameStatus == 1 || snap.GameFlow == "FoxIntermission")
            {
                SteerCurrentRotation();
            }

            if (snap.Game == "FoxGameMP_OS" && snap.GameStatus == 2 && !string.IsNullOrEmpty(snap.Level))
            {
                EnsureOnslaughtReady();
            }

            lastGameStatus = snap.GameStatus;
        }
    }

    private void AdvanceRotation()
    {
        if (_config.Maps.Count > 1)
        {
            if (_config.RandomMap)
            {
                int next = Random.Shared.Next(_config.Maps.Count);
                if (next == _mapCursor)
                {
                    next = (next + 1) % _config.Maps.Count;
                }
                _mapCursor = next;
            }
            else
            {
                _mapCursor = (_mapCursor + 1) % _config.Maps.Count;
            }
        }

        if (_config.Modes.Count > 1)
        {
            if (_config.RandomMode)
            {
                int next = Random.Shared.Next(_config.Modes.Count);
                if (next == _modeCursor)
                {
                    next = (next + 1) % _config.Modes.Count;
                }
                _modeCursor = next;
            }
            else
            {
                _modeCursor = (_modeCursor + 1) % _config.Modes.Count;
            }
        }
    }

    private (string CurrentMap, string NextMap, string GameClass) GetCurrentRotationTarget()
    {
        string currentMap = _config.Maps.Count > 0
            ? _config.Maps[_mapCursor % _config.Maps.Count]
            : (!string.IsNullOrEmpty(_config.Map)
                ? _config.Map
                : Catalog.MapByIndex(_config.MapIndex)?.Package ?? "HeloDeck");

        string nextMap = _config.Maps.Count > 1
            ? _config.Maps[(_mapCursor + 1) % _config.Maps.Count]
            : currentMap;

        string modeToken = _config.Modes.Count > 0
            ? _config.Modes[_modeCursor % _config.Modes.Count]
            : (!string.IsNullOrEmpty(_config.GameClass)
                ? _config.GameClass
                : Catalog.ModeByIndex(_config.GameIndex)?.GameClass ?? "FoxGame.FoxGameMP_TDM");

        string gameClass = Catalog.FindMode(modeToken)?.GameClass ?? modeToken;
        return (currentMap, nextMap, gameClass);
    }

    public void SteerCurrentRotation(int minPlayers = 1)
    {
        (string curMap, string nextMap, string gameClass) = GetCurrentRotationTarget();
        SteerRotation(curMap, nextMap, gameClass, minPlayers);
    }

    public void SteerRotation(string? mapName, string? nextName, string? gameClass, int minPlayers)
    {
        if (_proc is null || _engine is null || _layout is null || _objects is null)
        {
            return;
        }

        uint gri = GetGri();
        if (gri == 0)
        {
            return;
        }

        bool dirty = false;
        if (!string.IsNullOrWhiteSpace(mapName))
        {
            int? index = ResolveMapIndex(mapName);
            int? nxt = !string.IsNullOrWhiteSpace(nextName) ? ResolveMapIndex(nextName) : index;
            if (index is not null)
            {
                WriteByte(gri, "FoxGRI", "NextMapIndex", index.Value);
                WriteByte(gri, "FoxGRI", "NextNextMapIndex", nxt ?? index.Value);
                dirty = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(gameClass))
        {
            uint classPtr = ResolveClassPtr(gameClass);
            if (classPtr != 0)
            {
                WriteU32(gri, "FoxGRI", "NextGameClass", classPtr);
                dirty = true;
            }
        }

        if (minPlayers > 0)
        {
            int? flowOff = _layout.Off("FoxGRI", "GameFlow");
            uint flow = flowOff is not null ? _proc.ReadU32(gri + (uint)flowOff.Value) : 0u;
            if (flow != 0 && _objects.GetClassName(flow) == "FoxIntermission")
            {
                WriteU32(flow, "FoxIntermission", "MinRequiredPlayersToStart", (uint)minPlayers);
                dirty = true;
            }
        }

        if (dirty)
        {
            MarkNetDirty(gri);
        }
    }

    private void RefreshDlcUnlockables()
    {
        if (_proc is null || _objects is null || _engine is null)
        {
            return;
        }

        try
        {
            uint store = 0;
            foreach (uint obj in _objects.GetAll())
            {
                if (_objects.GetClassName(obj) == "FoxDataStore_Unlockables" &&
                    _objects.GetName(obj) != "Default__FoxDataStore_Unlockables")
                {
                    store = obj;
                    break;
                }
            }

            if (store == 0)
            {
                return;
            }

            Dictionary<string, int> nmap = _objects.Names.Find(["Registered", "GenerateCachedUnlocks"]);
            if (!nmap.TryGetValue("Registered", out int regIdx) ||
                !nmap.TryGetValue("GenerateCachedUnlocks", out int genIdx))
            {
                return;
            }

            // Zero TArray.Num for UpperBody..Magazine arrays before calling Registered().
            uint[] numOffsets = [0xB8, 0xC4, 0xD0, 0xDC, 0xE8, 0xF4, 0x100, 0x10C];
            byte[] zero4 = new byte[4];
            foreach (uint off in numOffsets)
            {
                _proc.Write(store + off, zero4);
            }

            _engine.CallOnObject(store, regIdx, zero4);
            _engine.CallOnObject(store, genIdx);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"RefreshDlcUnlockables failed: {ex.Message}");
        }
    }

    private bool LoginMain()
    {
        if (_engine is null || _layout is null)
        {
            return false;
        }

        int? gameOff = _layout.Off("WorldInfo", "Game");
        int? onlineOff = _layout.Off("GameInfo", "OnlineSub");
        if (gameOff is null || onlineOff is null)
        {
            return false;
        }

        return _engine.LoginServer(gameOff.Value, onlineOff.Value, "gameserver", "shim");
    }

    private bool Relisten()
    {
        if (_engine is null || _engine.GetGWorld() == 0 || _engine.GetWorldInfo() == 0 || _engine.GetNetDriver() != 0)
        {
            return false;
        }

        _engine.Listen(Port);
        return true;
    }

    private bool ClearBool(uint obj, string cls, string prop)
    {
        if (obj == 0 || _proc is null || _layout is null)
        {
            return false;
        }

        int? off = _layout.Off(cls, prop);
        uint mask = _layout.Mask(cls, prop);
        if (off is null || mask == 0)
        {
            return false;
        }

        uint cur = _proc.ReadU32(obj + (uint)off.Value);
        if ((cur & mask) != 0)
        {
            byte[] buf = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, cur & ~mask);
            _proc.Write(obj + (uint)off.Value, buf);
            return true;
        }

        return false;
    }

    private bool ClearOnslaughtTournamentDefault()
    {
        if (_proc is null || _objects is null || _layout is null)
        {
            return false;
        }

        if (_layout.Off("FoxGame", "bForceTournamentMode") is null)
        {
            return false;
        }

        try
        {
            foreach (uint obj in _objects.GetAll())
            {
                if (_objects.GetName(obj) == "Default__FoxGameMP_OS" &&
                    _objects.GetClassName(obj) == "FoxGameMP_OS")
                {
                    ClearBool(obj, "FoxGame", "bForceTournamentMode");
                    return true;
                }
            }
        }
        catch
        {
            // Non-fatal.
        }

        return false;
    }

    private void ClearWorldTournamentMode()
    {
        if (_proc is null || _engine is null || _layout is null)
        {
            return;
        }

        uint wi = _engine.GetWorldInfo();
        if (wi == 0)
        {
            return;
        }

        ClearBool(wi, "WorldInfo", "bTournamentMode");
        int? gameOff = _layout.Off("WorldInfo", "Game");
        uint game = gameOff is not null ? _proc.ReadU32(wi + (uint)gameOff.Value) : 0u;
        if (game != 0)
        {
            ClearBool(game, "FoxGame", "bForceTournamentMode");
        }
    }

    private void EnsureOnslaughtReady()
    {
        if (_engine is null || _layout is null)
        {
            return;
        }

        ClearWorldTournamentMode();
        int? gameOff = _layout.Off("WorldInfo", "Game");
        int? griOff = _layout.Off("WorldInfo", "GRI");
        int startFn = _layout.GetFunctionName("StartMatch");
        int endLobbyFn = _layout.GetFunctionName("EndGameLobby");
        if (gameOff is not null && griOff is not null && startFn != 0 && endLobbyFn != 0)
        {
            _engine.CallOnGame(startFn, gameOff.Value);
            _engine.CallOnWorldField(griOff.Value, endLobbyFn);
        }
    }

    private bool ReadBasicProfileForPlayer(int playerId)
    {
        if (_proc is null || _engine is null || _layout is null)
        {
            return false;
        }

        using (_proc.StrictReads())
        {
            uint gri = GetGri();
            int? priArrayOff = _layout.Off("GameReplicationInfo", "PRIArray");
            int? pidOff = _layout.Off("PlayerReplicationInfo", "PlayerID");
            int? gameOff = _layout.Off("WorldInfo", "Game");
            int readFn = _layout.GetFunctionName("ReadBasicProfileForPlayer");
            if (gri == 0 || priArrayOff is null || pidOff is null || gameOff is null || readFn == 0)
            {
                return false;
            }

            foreach (uint pri in _proc.ReadTArray(gri + (uint)priArrayOff.Value, PriLimit))
            {
                if (_proc.ReadI32(pri + (uint)pidOff.Value) == playerId)
                {
                    byte[] parm = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(parm, pri);
                    _engine.CallOnGame(readFn, gameOff.Value, parm);
                    return true;
                }
            }

            return false;
        }
    }

    public MatchSnapshot TakeSnapshotStrict()
    {
        if (_proc is null)
        {
            throw new InvalidOperationException("Process not running.");
        }

        using (_proc.StrictReads())
        {
            return TakeSnapshotInternal();
        }
    }

    private MatchSnapshot TakeSnapshotInternal()
    {
        Win32Process p = _proc!;
        Ue3Layout lay = _layout!;
        BlrEnginePatcher eng = _engine!;
        Ue3Objects objs = _objects!;

        bool listening = eng.GetNetDriver() != 0;
        uint world = eng.GetGWorld();
        uint wi = eng.GetWorldInfo();
        if (world == 0 || wi == 0)
        {
            return new MatchSnapshot(string.Empty, string.Empty, listening, false, 0, 0, null, 0, false, string.Empty, string.Empty, []);
        }

        string map = objs.GetOuterName(world);
        uint game = p.ReadU32(wi + (uint)lay.Off("WorldInfo", "Game")!.Value);
        uint gri = p.ReadU32(wi + (uint)lay.Off("WorldInfo", "GRI")!.Value);
        string gameClass = objs.GetClassName(game);
        string level = FindPrimaryStreamedLevel(wi);

        if (gri == 0)
        {
            return new MatchSnapshot(map, gameClass, listening, false, 0, 0, null, 0, false, string.Empty, level, []);
        }

        bool Flag(uint obj, string cls, string prop)
        {
            int? off = lay.Off(cls, prop);
            uint mask = lay.Mask(cls, prop);
            return obj != 0 && off is not null && mask != 0 && (p.ReadU32(obj + (uint)off.Value) & mask) != 0;
        }

        bool matchOver = Flag(gri, "GameReplicationInfo", "bMatchIsOver") || Flag(game, "FoxGame", "bGameEnded");
        int elapsed = p.ReadI32(gri + (uint)lay.Off("GameReplicationInfo", "ElapsedTime")!.Value);
        int remaining = p.ReadI32(gri + (uint)lay.Off("GameReplicationInfo", "RemainingTime")!.Value);

        int? menuTime = ReadOptionalByte(gri, "FoxGRI", "MenuTimeRemaining");
        int? gsByte = ReadOptionalByte(gri, "FoxGRI", "GameStatus");
        int gameStatus = gsByte ?? 0;
        bool gsKnown = gsByte is not null;

        int? flowOff = lay.Off("FoxGRI", "GameFlow");
        uint flowPtr = flowOff is not null ? p.ReadU32(gri + (uint)flowOff.Value) : 0u;
        string gameFlow = flowPtr != 0 ? objs.GetClassName(flowPtr) : string.Empty;

        var players = new List<PlayerSnapshot>();
        int? priOff = lay.Off("GameReplicationInfo", "PRIArray");
        if (priOff is not null)
        {
            foreach (uint pri in p.ReadTArray(gri + (uint)priOff.Value, PriLimit))
            {
                if (pri == 0)
                {
                    continue;
                }

                uint teamPtr = p.ReadU32(pri + (uint)lay.Off("PlayerReplicationInfo", "Team")!.Value);
                int team = teamPtr != 0 ? p.ReadI32(teamPtr + (uint)lay.Off("TeamInfo", "TeamIndex")!.Value) : -1;
                int? assistsOff = lay.Off("FoxPRI", "Assists");
                int assists = assistsOff is not null ? p.ReadByte(pri + (uint)assistsOff.Value) : 0;

                int baseKills = p.ReadI32(pri + (uint)lay.Off("PlayerReplicationInfo", "Kills")!.Value);
                int baseDeaths = p.ReadI32(pri + (uint)lay.Off("PlayerReplicationInfo", "Deaths")!.Value);
                int totalKills = Math.Max(0, ReadOptionalI32(pri, "FoxPRI", "TotalKills") ?? 0);
                int totalDeaths = Math.Max(0, ReadOptionalI32(pri, "FoxPRI", "TotalDeaths") ?? 0);
                int roundXp = Math.Max(0, ReadOptionalI32(pri, "FoxPRI", "TotalExperienceGainedThroughRounds") ?? 0);
                int priScore = (int)p.ReadF32(pri + (uint)lay.Off("PlayerReplicationInfo", "Score")!.Value);

                players.Add(new PlayerSnapshot(
                    PlayerId: p.ReadI32(pri + (uint)lay.Off("PlayerReplicationInfo", "PlayerID")!.Value),
                    UserId: (int)p.ReadU32(pri + (uint)lay.Off("PlayerReplicationInfo", "UniqueId")!.Value),
                    Name: p.ReadFString(pri + (uint)lay.Off("PlayerReplicationInfo", "PlayerName")!.Value),
                    Team: team,
                    Kills: Math.Max(baseKills, totalKills),
                    Deaths: Math.Max(baseDeaths, totalDeaths),
                    Assists: assists,
                    Score: roundXp > 0 ? roundXp : priScore,
                    IsBot: Flag(pri, "PlayerReplicationInfo", "bBot"),
                    IsSpectator: Flag(pri, "PlayerReplicationInfo", "bOnlySpectator"),
                    IsInactive: Flag(pri, "PlayerReplicationInfo", "bIsInactive")));
            }
        }

        return new MatchSnapshot(map, gameClass, listening, matchOver, elapsed, remaining, menuTime, gameStatus, gsKnown, gameFlow, level, players);
    }

    private string FindPrimaryStreamedLevel(uint worldInfo)
    {
        if (_proc is null || _layout is null || _objects is null)
        {
            return string.Empty;
        }

        int? streamOff = _layout.Off("WorldInfo", "StreamingLevels");
        int? pkgOff = _layout.Off("LevelStreaming", "PackageName");
        if (streamOff is null || pkgOff is null)
        {
            return string.Empty;
        }

        foreach (uint level in _proc.ReadTArray(worldInfo + (uint)streamOff.Value, 64))
        {
            if (level == 0)
            {
                continue;
            }

            int idx = _proc.ReadI32(level + (uint)pkgOff.Value);
            string? label = idx > 0 ? _objects.Names.Get(idx) : null;
            if (!string.IsNullOrEmpty(label) && label != "None")
            {
                MapInfo? info = FindMap(label);
                if (info is not null)
                {
                    return info.Package;
                }
            }
        }

        return string.Empty;
    }

    private int? ResolveMapIndex(string name)
    {
        MapInfo? info = FindMap(name);
        Dictionary<string, int> table = GetProviderIndexes();
        string[] keys = info is not null ? [info.Package, info.Provider, info.Name] : [name];
        foreach (string key in keys)
        {
            if (table.TryGetValue(key, out int hit))
            {
                return hit;
            }
        }

        return info is not null && table.Count == 0 ? info.Index : null;
    }

    private Dictionary<string, int> GetProviderIndexes()
    {
        if (_providerCache.Count > 0 || _proc is null || _layout is null)
        {
            return _providerCache;
        }

        uint gri = GetGri();
        int? storeOff = _layout.Off("FoxGRI", "MenuItemsDataStore");
        int? mapsOff = _layout.Off("FoxDataStore_MenuItems", "MapProviders");
        int? nameOff = _layout.Off("FoxDataProvider_MapInfo", "MapName");
        if (gri == 0 || storeOff is null || mapsOff is null || nameOff is null)
        {
            return _providerCache;
        }

        uint store = _proc.ReadU32(gri + (uint)storeOff.Value);
        if (store == 0)
        {
            return _providerCache;
        }

        uint[] providers = _proc.ReadTArray(store + (uint)mapsOff.Value, 64);
        for (int i = 0; i < providers.Length; i++)
        {
            if (providers[i] == 0)
            {
                continue;
            }

            string label = _proc.ReadFString(providers[i] + (uint)nameOff.Value);
            if (!string.IsNullOrEmpty(label))
            {
                _providerCache.TryAdd(label, i);
            }
        }

        return _providerCache;
    }

    private uint ResolveClassPtr(string dotted)
    {
        int dot = dotted.LastIndexOf('.');
        string shortName = dot >= 0 ? dotted[(dot + 1)..] : dotted;
        if (_classCache.TryGetValue(shortName, out uint cached))
        {
            return cached;
        }

        if (_objects is null)
        {
            return 0;
        }

        var wanted = new HashSet<string>(
            Catalog.Modes.Select(static m => m.GameClass[(m.GameClass.LastIndexOf('.') + 1)..]),
            StringComparer.OrdinalIgnoreCase)
        {
            shortName
        };

        foreach (uint obj in _objects.GetAll())
        {
            string name = _objects.GetName(obj);
            if (wanted.Contains(name) && !_classCache.ContainsKey(name) && _objects.GetClassName(obj) == "Class")
            {
                _classCache[name] = obj;
            }
        }

        return _classCache.TryGetValue(shortName, out uint ptr) ? ptr : 0u;
    }

    private uint GetGri()
    {
        if (_proc is null || _engine is null || _layout is null)
        {
            return 0;
        }

        uint wi = _engine.GetWorldInfo();
        int? griOff = _layout.Off("WorldInfo", "GRI");
        return wi != 0 && griOff is not null ? _proc.ReadU32(wi + (uint)griOff.Value) : 0u;
    }

    private int ResolveFunction(string name)
    {
        if (_layout is not null && _layout.TryGetFunctionName(name, out int idx) && idx != 0)
        {
            return idx;
        }

        if (_objects is not null && _objects.Names.Find([name]).TryGetValue(name, out int found))
        {
            return found;
        }

        return 0;
    }

    private void WriteByte(uint obj, string cls, string prop, int value)
    {
        int? off = _layout?.Off(cls, prop);
        if (obj != 0 && off is not null && _proc is not null)
        {
            _proc.Write(obj + (uint)off.Value, [unchecked((byte)value)]);
        }
    }

    private void WriteU32(uint obj, string cls, string prop, uint value)
    {
        int? off = _layout?.Off(cls, prop);
        if (obj != 0 && off is not null && _proc is not null)
        {
            byte[] buf = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
            _proc.Write(obj + (uint)off.Value, buf);
        }
    }

    private void MarkNetDirty(uint actor)
    {
        int? off = _layout?.Off("Actor", "bNetDirty");
        uint mask = _layout?.Mask("Actor", "bNetDirty") ?? 0;
        if (actor == 0 || off is null || mask == 0 || _proc is null)
        {
            return;
        }

        uint cur = _proc.ReadU32(actor + (uint)off.Value);
        byte[] buf = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, cur | mask);
        _proc.Write(actor + (uint)off.Value, buf);
    }

    private int? ReadOptionalByte(uint obj, string cls, string prop)
    {
        int? off = _layout?.Off(cls, prop);
        if (obj == 0 || off is null || _proc is null)
        {
            return null;
        }

        byte[] raw = _proc.Read(obj + (uint)off.Value, 1);
        return raw.Length == 1 ? raw[0] : null;
    }

    private int? ReadOptionalI32(uint obj, string cls, string prop)
    {
        int? off = _layout?.Off(cls, prop);
        if (obj == 0 || off is null || _proc is null)
        {
            return null;
        }

        return _proc.ReadI32(obj + (uint)off.Value);
    }

    private void CheckBoot(DateTime deadline, string step, CancellationToken ct)
    {
        if (_cancelled || ct.IsCancellationRequested)
        {
            throw new OperationCanceledException($"Boot cancelled during {step}.");
        }

        if (_proc is not null && !_proc.IsAlive())
        {
            throw new InvalidOperationException($"BLR.exe exited during {step} (code {_proc.GetExitCode()}).");
        }

        if (DateTime.UtcNow > deadline)
        {
            throw new TimeoutException($"Timed out during {step}.");
        }
    }

    private static Dictionary<string, string> MergeRules(
        IReadOnlyDictionary<string, string> advertised,
        IReadOnlyDictionary<string, string> hidden)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in hidden)
        {
            merged[kv.Key] = kv.Value;
        }
        foreach (var kv in advertised)
        {
            merged[kv.Key] = kv.Value;
        }
        return merged;
    }

    private static async Task SafeInvoke(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch
        {
            // Swallow transient send errors during shutdown.
        }
    }

    private void TerminateProcessOnly()
    {
        Win32Process? proc = _proc;
        _proc = null;
        _engine = null;
        _objects = null;
        _layout = null;
        _mods.Dispose();
        _mods = HostedMods.None;

        if (proc is not null)
        {
            try
            {
                proc.Terminate(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Best effort.
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    public async Task StopAsync()
    {
        _cancelled = true;
        if (_watchCts is not null)
        {
            await _watchCts.CancelAsync().ConfigureAwait(false);
        }

        if (_watchTask is not null)
        {
            try
            {
                await _watchTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancellation.
            }
            _watchTask = null;
        }

        _watchCts?.Dispose();
        _watchCts = null;

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            TerminateProcessOnly();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifecycleGate.Dispose();
    }
}
