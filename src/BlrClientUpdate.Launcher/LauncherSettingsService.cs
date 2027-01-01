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

    [JsonPropertyName("update_url")]
    public string UpdateUrl { get; set; } = LauncherSettingsService.DefaultUpdateUrl;

    [JsonPropertyName("publisher_key")]
    public string PublisherKey { get; set; } = string.Empty;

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

    [JsonPropertyName("scope_fix_scale")]
    public double ScopeFixScale { get; set; } = LauncherSettingsService.DefaultScopeFixScale;

    /// <summary>Folder of a paused full-game install. Only written to <c>launcher.json</c> while there is one.</summary>
    [JsonPropertyName("unfinished_game_install")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnfinishedGameInstall { get; set; }

    /// <summary>
    /// Returns the configured publisher public key override when non-empty, or the default pinned key.
    /// </summary>
    [JsonIgnore]
    public string EffectivePublisherKey =>
        string.IsNullOrWhiteSpace(PublisherKey)
            ? LauncherSettingsService.DefaultPublisherPublicKey
            : PublisherKey.Trim();
}

/// <summary>
/// Reads and atomically writes <c>launcher.json</c> next to <c>BLRC Launcher.exe</c> using
/// <see cref="AppContext.BaseDirectory"/> (single-file publish safe; never uses <c>Assembly.Location</c>).
/// </summary>
public sealed class LauncherSettingsService
{
    /// <summary>
    /// Default public player update server URL.
    /// Overridable via <c>launcher.json</c> or the launcher's Settings dialog (empty disables online checks).
    /// </summary>
    public const string DefaultUpdateUrl = "https://client-updates.blr-au.com";

    /// <summary>
    /// Default pinned Ed25519 publisher public key (fingerprint <c>9ded:5678:4082:b209:7b18:ed58:9733:bcef</c>).
    /// Overridable via <c>launcher.json</c> <c>publisher_key</c> or the launcher's Settings dialog.
    /// </summary>
    public const string DefaultPublisherPublicKey = "We/s+4fIQf3EKDRKuCtg25pKtyoi6YP9gMNV8noCC1U=";

    /// <summary>
    /// Expected SHA-256 prefix fingerprint of <see cref="DefaultPublisherPublicKey"/>.
    /// </summary>
    public const string DefaultPublisherKeyFingerprint = "9ded:5678:4082:b209:7b18:ed58:9733:bcef";

    /// <summary>Default UE3 launch option flags.</summary>
    public const string DefaultLaunchArgs = "-windowed";

    /// <summary>Default for the Y-FOV scope fix option (<c>-scopefix</c>).</summary>
    public const bool DefaultScopeFix302 = false;

    /// <summary>Default scale of the Y-FOV scope fix. 0.8 gives the scope size of 3.02.</summary>
    public const double DefaultScopeFixScale = 0.8;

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

    /// <summary>Settings filename placed in <see cref="AppContext.BaseDirectory"/>.</summary>
    public const string SettingsFileName = "launcher.json";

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
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            string exeName = Path.GetFileName(processPath);
            if (!exeName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
                !exeName.StartsWith("testhost", StringComparison.OrdinalIgnoreCase))
            {
                string? exeDir = Path.GetDirectoryName(processPath);
                if (!string.IsNullOrWhiteSpace(exeDir))
                {
                    return Path.Combine(exeDir, SettingsFileName);
                }
            }
        }

        return Path.Combine(AppContext.BaseDirectory, SettingsFileName);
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
    /// Loads <c>launcher.json</c> if it exists and is valid JSON; otherwise returns clean defaults.
    /// </summary>
    public LauncherSettings Load()
    {
        if (!File.Exists(SettingsFilePath))
        {
            return Normalize(new LauncherSettings(), mergeDefaultServers: false);
        }

        try
        {
            string raw = File.ReadAllText(SettingsFilePath, Encoding.UTF8);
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
        settings.InstalledRelease = clean.InstalledRelease;
        settings.Args = clean.Args;
        settings.Selected = clean.Selected;
        settings.Servers = clean.Servers;
        settings.Account = clean.Account;
        settings.AutoStopHostedServerOnLeave = clean.AutoStopHostedServerOnLeave;
        settings.ScopeFix302 = clean.ScopeFix302;
        settings.ScopeFixScale = clean.ScopeFixScale;
        settings.UnfinishedGameInstall = clean.UnfinishedGameInstall;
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

        return new LauncherSettings
        {
            Install = (source.Install ?? string.Empty).Trim(),
            UpdateUrl = normalizedUrl,
            PublisherKey = (source.PublisherKey ?? string.Empty).Trim(),
            InstalledRelease = (source.InstalledRelease ?? string.Empty).Trim(),
            Args = normalizedArgs,
            Selected = selected,
            Servers = validServers,
            Account = (source.Account ?? string.Empty).Trim(),
            AutoStopHostedServerOnLeave = source.AutoStopHostedServerOnLeave,
            ScopeFix302 = source.ScopeFix302,
            ScopeFixScale = NormalizeScopeFixScale(source.ScopeFixScale),
            UnfinishedGameInstall = string.IsNullOrWhiteSpace(source.UnfinishedGameInstall) ? null : source.UnfinishedGameInstall.Trim()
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
