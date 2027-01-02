using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>
/// Named game server entry persisted in <c>launcher.json</c>.
/// </summary>
public sealed record ServerEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("host")] string Host)
{
    [JsonIgnore]
    public string DisplayLabel => $"{Name}  ({Host})";

    public override string ToString() => DisplayLabel;
}

/// <summary>
/// Player launcher configuration stored beside <c>BLRC Launcher.exe</c> in <c>launcher.json</c>.
/// Passwords are never included in this model or persisted to disk.
/// </summary>
public sealed class LauncherSettings
{
    [JsonPropertyName("install")]
    public string Install { get; set; } = string.Empty;

    /// <summary>Update address. Empty means offline play.</summary>
    [JsonIgnore]
    public string UpdateUrl { get; set; } = LauncherSettingsService.DefaultUpdateUrl;

    /// <summary>
    /// What the file holds: only an address that the player changed. So a later launcher can move to a new default.
    /// Launcher v1.0.7 always wrote its default, which counts as unchanged too.
    /// </summary>
    [JsonPropertyName("update_url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StoredUpdateUrl
    {
        get => UpdateUrl == LauncherSettingsService.DefaultUpdateUrl ? null : UpdateUrl;
        set => UpdateUrl = value is null || value.Trim().TrimEnd('/') == LauncherSettingsService.V107UpdateUrl
            ? LauncherSettingsService.DefaultUpdateUrl
            : value;
    }

    [JsonPropertyName("publisher_key")]
    public string PublisherKey { get; set; } = string.Empty;

    /// <summary>Public key that must sign map mods, or empty for the default ones. For test servers.</summary>
    [JsonPropertyName("map_key")]
    public string MapKey { get; set; } = string.Empty;

    [JsonPropertyName("installed_release")]
    public string InstalledRelease { get; set; } = string.Empty;

    [JsonPropertyName("args")]
    public string Args { get; set; } = LauncherSettingsService.DefaultLaunchArgs;

    [JsonPropertyName("selected")]
    public string Selected { get; set; } = LauncherSettingsService.DefaultSelectedServerName;

    [JsonPropertyName("servers")]
    public List<ServerEntry> Servers { get; set; } = LauncherSettingsService.GetDefaultServers();

    [JsonPropertyName("account")]
    public string Account { get; set; } = string.Empty;

    [JsonPropertyName("auto_stop_hosted_server_on_leave")]
    public bool AutoStopHostedServerOnLeave { get; set; }

    [JsonPropertyName("scope_fix_302")]
    public bool ScopeFix302 { get; set; } = LauncherSettingsService.DefaultScopeFix302;

    [JsonPropertyName("scope_size")]
    public double ScopeFixScale { get; set; } = LauncherSettingsService.DefaultScopeFixScale;

    /// <summary>The scope size from a launcher with the old default. It is only read.</summary>
    [JsonPropertyName("scope_fix_scale")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? OldScopeFixScale { get; set; }

    /// <summary>
    /// Returns the configured publisher public key override when non-empty, or the default pinned key.
    /// </summary>
    [JsonIgnore]
    public string EffectivePublisherKey =>
        string.IsNullOrWhiteSpace(PublisherKey)
            ? LauncherSettingsService.DefaultPublisherPublicKey
            : PublisherKey.Trim();

    [JsonIgnore]
    public IReadOnlyCollection<string> EffectiveMapKeys =>
        string.IsNullOrWhiteSpace(MapKey) ? LauncherSettingsService.DefaultMapPublicKeys : [MapKey.Trim()];
}

/// <summary>
/// Reads and atomically writes <c>launcher.json</c> next to <c>BLRC Launcher.exe</c> using
/// <see cref="AppContext.BaseDirectory"/> (single-file publish safe; never uses <c>Assembly.Location</c>).
/// </summary>
public sealed class LauncherSettingsService
{
    /// <summary>Update address of launcher v1.0.7. The beta launcher gets the live files from it when it puts them back.</summary>
    public const string V107UpdateUrl = "https://client-updates.blr-au.com";

    /// <summary>Update address of the live releases on Cloudflare R2.</summary>
    public const string LiveUpdateUrl = "https://client-updates-r2.blr-au.com";

    /// <summary>Update address of the beta releases on Cloudflare R2.</summary>
    public const string BetaUpdateUrl = "https://client-updates-beta.blr-au.com";

    /// <summary>
    /// Default public player update server URL of this build.
    /// Overridable via <c>launcher.json</c> or the launcher's Settings dialog (empty disables online checks).
    /// </summary>
    public static string DefaultUpdateUrl { get; } = BlrConstants.Version.IsBeta ? BetaUpdateUrl : LiveUpdateUrl;

    /// <summary>
    /// Default pinned Ed25519 publisher public key (fingerprint <c>9ded:5678:4082:b209:7b18:ed58:9733:bcef</c>).
    /// Overridable via <c>launcher.json</c> <c>publisher_key</c> or the launcher's Settings dialog.
    /// </summary>
    public const string DefaultPublisherPublicKey = "We/s+4fIQf3EKDRKuCtg25pKtyoi6YP9gMNV8noCC1U=";

    /// <summary>
    /// Expected SHA-256 prefix fingerprint of <see cref="DefaultPublisherPublicKey"/>.
    /// </summary>
    public const string DefaultPublisherKeyFingerprint = "9ded:5678:4082:b209:7b18:ed58:9733:bcef";

    /// <summary>
    /// Pinned Ed25519 public keys of map mods. The key of the game updates is not one of them, because maps are signed
    /// automatically when a moderator approves them. The main server and the nodes have the same keys.
    /// </summary>
    public static IReadOnlyCollection<string> DefaultMapPublicKeys { get; } =
    [
        "nx4Q/thbOibK9dPay58pnIYF+/3CIKkMsCP8ADFiC9Q=", // 666a:9809:4de2:4f47:8667:3a88:5631:1e27, Manager, signs approved maps
        "ArfPkAgsocuZiUiEdh7nWTwyhbwhlkjuWBpEQAHFafQ=" // b941:a0e2:0e5e:1580:a871:eddc:947a:b24b, for signing by hand
    ];

    /// <summary>Default UE3 launch option flags.</summary>
    public const string DefaultLaunchArgs = "-windowed";

    /// <summary>Default for the Y-FOV scope fix option (<c>-scopefix</c>).</summary>
    public const bool DefaultScopeFix302 = false;

    /// <summary>Default scale of the Y-FOV scope fix, the scope size of 3.02.</summary>
    public const double DefaultScopeFixScale = 0.5;

    /// <summary>Default scale up to 1.1.0-beta.1. It draws scopes smaller than 3.02, and is read as the new default.</summary>
    private const double OldDefaultScopeFixScale = 0.8;

    public const double MinScopeFixScale = 0.3;

    public const double MaxScopeFixScale = 1.2;

    /// <summary>
    /// Returns the scale in the slider range, in steps of 0.05. Returns the default for a value that is not a number.
    /// </summary>
    public static double NormalizeScopeFixScale(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return DefaultScopeFixScale;
        }

        double clamped = Math.Clamp(value, MinScopeFixScale, MaxScopeFixScale);
        return Math.Round(clamped * 20.0, MidpointRounding.AwayFromZero) / 20.0;
    }

    /// <summary>Default selected game server entry name.</summary>
    public const string DefaultSelectedServerName = "US / AU";

    private const string LiveSettingsFileName = "launcher.json";
    private const string BetaSettingsFileName = "launcher-beta.json";

    /// <summary>
    /// Settings filename placed in <see cref="AppContext.BaseDirectory"/>. The beta has its own, so it can be in the same
    /// folder as the live launcher.
    /// </summary>
    public static string SettingsFileName { get; } = BlrConstants.Version.IsBeta ? BetaSettingsFileName : LiveSettingsFileName;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions SettingsJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = false,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    private readonly object _writeGate = new();

    public LauncherSettingsService(string? settingsFilePath = null)
    {
        SettingsFilePath = string.IsNullOrWhiteSpace(settingsFilePath)
            ? GetDefaultSettingsPath()
            : Path.GetFullPath(settingsFilePath);
    }

    /// <summary>Full path to <c>launcher.json</c>.</summary>
    public string SettingsFilePath { get; }

    /// <summary>
    /// Resolves <c>launcher.json</c> beside <c>BLRC Launcher.exe</c>. Uses <see cref="Environment.ProcessPath"/>
    /// when running as the standalone launcher (so single-file self-extraction to <c>%TEMP%\.net</c> never hides
    /// <c>launcher.json</c> in a temp directory) and falls back to <see cref="AppContext.BaseDirectory"/> under test hosts.
    /// </summary>
    public static string GetDefaultSettingsPath()
    {
        string? exeDir = Path.GetDirectoryName(LauncherSwap.GetProgramPath());
        return Path.Combine(string.IsNullOrWhiteSpace(exeDir) ? AppContext.BaseDirectory : exeDir, SettingsFileName);
    }

    /// <summary>
    /// Returns a fresh list of built-in default game servers.
    /// </summary>
    public static List<ServerEntry> GetDefaultServers() =>
    [
        new ServerEntry("US / AU", "au-main.blr-au.com"),
        new ServerEntry("Localhost", "127.0.0.1")
    ];

    /// <summary>
    /// Removes any token containing <c>?user=</c> or <c>?password=</c> (case-insensitive) from user launch options
    /// so credentials are never persisted into <c>launcher.json</c>.
    /// </summary>
    public static string StripCredentialTokens(string? args)
    {
        if (string.IsNullOrWhiteSpace(args))
        {
            return string.Empty;
        }

        string[] tokens = args.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(tokens.Length);
        foreach (string token in tokens)
        {
            if (token.Contains("?user=", StringComparison.OrdinalIgnoreCase) ||
                token.Contains("?password=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            kept.Add(token);
        }

        return string.Join(' ', kept);
    }

    /// <summary>
    /// Loads the settings file if it exists and is valid JSON; otherwise returns clean defaults. Without a settings file,
    /// the beta starts with a copy of the live launcher's settings from the same folder, and the other way round.
    /// </summary>
    public LauncherSettings Load()
    {
        if (File.Exists(SettingsFilePath))
        {
            return LoadFile(SettingsFilePath);
        }

        string otherFileName = SettingsFileName == BetaSettingsFileName ? LiveSettingsFileName : BetaSettingsFileName;
        LauncherSettings copy = LoadFile(Path.Combine(Path.GetDirectoryName(SettingsFilePath)!, otherFileName));

        // These belong to the other launcher's releases.
        copy.UpdateUrl = DefaultUpdateUrl;
        copy.PublisherKey = string.Empty;
        copy.InstalledRelease = string.Empty;
        return copy;
    }

    private static LauncherSettings LoadFile(string path)
    {
        if (!File.Exists(path))
        {
            return Normalize(new LauncherSettings(), mergeDefaultServers: false);
        }

        try
        {
            string raw = File.ReadAllText(path, Encoding.UTF8);
            LauncherSettings? parsed = JsonSerializer.Deserialize<LauncherSettings>(raw, SettingsJsonOptions);
            if (parsed is null)
            {
                return Normalize(new LauncherSettings(), mergeDefaultServers: false);
            }

            return Normalize(parsed, mergeDefaultServers: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Normalize(new LauncherSettings(), mergeDefaultServers: false);
        }
    }

    /// <summary>
    /// Sanitizes and atomically writes <paramref name="settings"/> to <see cref="SettingsFilePath"/>
    /// via a temporary <c>.partial</c> file and <see cref="File.Move(string, string, bool)"/>.
    /// </summary>
    public void Save(LauncherSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        LauncherSettings clean = Normalize(settings, mergeDefaultServers: false);
        string serialized = JsonSerializer.Serialize(clean, SettingsJsonOptions) + "\n";

        lock (_writeGate)
        {
            string? directory = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string partialPath = SettingsFilePath + ".partial";
            try
            {
                File.WriteAllText(partialPath, serialized, Utf8NoBom);
                File.Move(partialPath, SettingsFilePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(partialPath))
                {
                    try
                    {
                        File.Delete(partialPath);
                    }
                    catch
                    {
                        // Best-effort cleanup of temp partial settings file.
                    }
                }
            }
        }

        // Keep caller's in-memory instance normalized as well.
        settings.Install = clean.Install;
        settings.UpdateUrl = clean.UpdateUrl;
        settings.PublisherKey = clean.PublisherKey;
        settings.MapKey = clean.MapKey;
        settings.InstalledRelease = clean.InstalledRelease;
        settings.Args = clean.Args;
        settings.Selected = clean.Selected;
        settings.Servers = clean.Servers;
        settings.Account = clean.Account;
        settings.AutoStopHostedServerOnLeave = clean.AutoStopHostedServerOnLeave;
        settings.ScopeFix302 = clean.ScopeFix302;
        settings.ScopeFixScale = clean.ScopeFixScale;
        settings.OldScopeFixScale = null;
    }

    /// <summary>
    /// Verifies that <paramref name="exeOrLivePath"/> points to untouched stock v1.40 <c>BLR.exe</c> first;
    /// only updates <paramref name="settings"/> and writes <c>launcher.json</c> when verification succeeds.
    /// Leaves <c>launcher.json</c> completely untouched if verification fails.
    /// </summary>
    public async Task<string> VerifyAndSaveInstallAsync(
        string exeOrLivePath,
        LauncherSettings settings,
        CancellationToken cancellationToken = default,
        StockExePin? stockExePin = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        StockExePin effectivePin = stockExePin ?? StockExePin.Default;
        string verifiedLiveRoot = await StockExeVerifier
            .VerifyStockExeAsync(
                exeOrLivePath,
                expectedSize: effectivePin.Size,
                expectedSha256: effectivePin.Sha256,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        settings.Install = verifiedLiveRoot;
        Save(settings);
        return verifiedLiveRoot;
    }

    private static LauncherSettings Normalize(LauncherSettings source, bool mergeDefaultServers)
    {
        string normalizedUrl = (source.UpdateUrl ?? string.Empty).Trim().TrimEnd('/');
        string normalizedArgs = StripCredentialTokens(source.Args);

        var validServers = new List<ServerEntry>();
        if (source.Servers is { Count: > 0 })
        {
            foreach (ServerEntry entry in source.Servers)
            {
                if (entry is null)
                {
                    continue;
                }

                string name = (entry.Name ?? string.Empty).Trim();
                string host = (entry.Host ?? string.Empty).Trim();
                if (name.Length > 0 && host.Length > 0 && !HasWhitespaceOrControl(host))
                {
                    validServers.Add(new ServerEntry(name, host));
                }
            }
        }

        if (validServers.Count == 0)
        {
            validServers = GetDefaultServers();
        }
        else if (mergeDefaultServers)
        {
            var existingHosts = new HashSet<string>(
                validServers.Select(static s => s.Host),
                StringComparer.OrdinalIgnoreCase);
            foreach (ServerEntry def in GetDefaultServers())
            {
                if (!existingHosts.Contains(def.Host))
                {
                    validServers.Add(def);
                }
            }
        }

        string selected = (source.Selected ?? string.Empty).Trim();
        if (selected.Length == 0 || !validServers.Any(s => string.Equals(s.Name, selected, StringComparison.Ordinal)))
        {
            selected = validServers[0].Name;
        }

        double scopeFixScale = source.OldScopeFixScale is { } old && old != OldDefaultScopeFixScale
            ? old
            : source.ScopeFixScale;

        return new LauncherSettings
        {
            Install = (source.Install ?? string.Empty).Trim(),
            UpdateUrl = normalizedUrl,
            PublisherKey = (source.PublisherKey ?? string.Empty).Trim(),
            MapKey = (source.MapKey ?? string.Empty).Trim(),
            InstalledRelease = (source.InstalledRelease ?? string.Empty).Trim(),
            Args = normalizedArgs,
            Selected = selected,
            Servers = validServers,
            Account = (source.Account ?? string.Empty).Trim(),
            AutoStopHostedServerOnLeave = source.AutoStopHostedServerOnLeave,
            ScopeFix302 = source.ScopeFix302,
            ScopeFixScale = NormalizeScopeFixScale(scopeFixScale)
        };
    }

    private static bool HasWhitespaceOrControl(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }
}
