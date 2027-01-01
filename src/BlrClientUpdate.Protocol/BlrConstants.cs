using System.Reflection;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// Shared constants for the BLR v1.40 standalone C# launcher, publisher CLI, and client update server.
/// </summary>
public static class BlrConstants
{
    /// <summary>
    /// Version of this build. It comes from <c>Directory.Build.props</c>, which is the only place that sets it. A version
    /// with <c>-beta.N</c> makes the beta launcher: its own title, settings file, update address and release track.
    /// </summary>
    public static LauncherVersion Version { get; } = LauncherVersion.Parse(
        typeof(BlrConstants).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion);

    /// <summary>Window and product title displayed by the standalone player launcher.</summary>
    public static string LauncherDisplayTitle { get; } = $"BLRC Launcher 1.40 {Version.DisplayText}";

    /// <summary>Alias for <see cref="LauncherDisplayTitle"/>.</summary>
    public static string LauncherWindowTitle => LauncherDisplayTitle;

    /// <summary>Program version of the launcher and client update tooling.</summary>
    public static string ProgramVersion { get; } = $"v{Version}";

    /// <summary>HTTP User-Agent string sent by the launcher and CLI.</summary>
    public static string UserAgent { get; } = $"BLRC-Launcher/{ProgramVersion}";

    /// <summary>Normalized forward-slash path to stock v1.40 <c>BLR.exe</c> relative to <c>Live/</c>.</summary>
    public const string StockExeRelativePath = "Binaries/Win32/BLR.exe";

    /// <summary>Exact byte length of untouched stock v1.40 <c>BLR.exe</c> (Steam depot 209871).</summary>
    public const long StockExeSize = 20_518_400L;

    /// <summary>Lowercase hex SHA-256 of untouched stock v1.40 <c>BLR.exe</c>.</summary>
    public const string StockExeSha256 = "4032ed1c45e717757a280e4cfe2408bb0c4e366676b785f0ffd177c3054c13a5";

    /// <summary>Default Kestrel port for the private Admin UI and Publisher API.</summary>
    public const int DefaultAdminPort = 5020;

    /// <summary>Default Kestrel port for the read-only Public Player API.</summary>
    public const int DefaultPublicPort = 5120;

    /// <summary>Relative path to the client proxy DLL.</summary>
    public const string Dinput8RelativePath = "Binaries/Win32/dinput8.dll";

    /// <summary>Relative path to the client proxy server configuration INI.</summary>
    public const string BlrIniRelativePath = "Binaries/Win32/blr.ini";

    /// <summary>Allowlisted prefix for cooked DLC directories relative to <c>Live/</c>.</summary>
    public const string DlcDirectoryPrefix = "FoxGame/DLC/";

    /// <summary>Directory holding per-DLC INT localization files.</summary>
    public const string LocalizationDirectory = "FoxGame/Localization/INT";

    /// <summary>Filename prefix required in <see cref="LocalizationDirectory"/>.</summary>
    public const string LocalizationFilePrefix = "FoxGameContent_DLC_";

    /// <summary>Filename extension required in <see cref="LocalizationDirectory"/>.</summary>
    public const string LocalizationFileSuffix = ".int";

    /// <summary>Directory holding additive Wwise DLC soundbanks.</summary>
    public const string SoundBankDirectory = "FoxGame/CookedPCConsole";

    /// <summary>Filename prefix required in <see cref="SoundBankDirectory"/>.</summary>
    public const string SoundBankFilePrefix = "SB_DLC_";

    /// <summary>Filename extension required in <see cref="SoundBankDirectory"/>.</summary>
    public const string SoundBankFileSuffix = ".bnk";

    /// <summary>Install mode requiring exact byte size and SHA-256 match on disk.</summary>
    public const string InstallModeEnforce = "enforce";

    /// <summary>Install mode that seeds a missing file without overwriting an existing user file.</summary>
    public const string InstallModeIfMissing = "if_missing";

    /// <summary>Manifest signature algorithm identifier.</summary>
    public const string SigningAlgorithm = "ed25519";

    /// <summary>Canonical client release manifest schema version.</summary>
    public const int CurrentManifestFormat = 1;

    /// <summary>Canonical pin descriptor for stock v1.40 <c>BLR.exe</c>.</summary>
    public static StockExePin DefaultStockExePin { get; } = new(
        StockExeRelativePath,
        StockExeSize,
        StockExeSha256);
}
