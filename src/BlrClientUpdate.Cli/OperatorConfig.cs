using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Cli;

/// <summary>
/// Named Admin API server profile persisted in <c>~/.blr-client-update/config.json</c>.
/// </summary>
public sealed record SavedServerProfile(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("token")] string Token);

/// <summary>
/// On-disk JSON representation of <c>~/.blr-client-update/config.json</c>.
/// </summary>
public sealed record OperatorConfigFile(
    [property: JsonPropertyName("default_server")] string? DefaultServer = null,
    [property: JsonPropertyName("servers")] IReadOnlyList<SavedServerProfile>? Servers = null)
{
    public static OperatorConfigFile Empty { get; } = new(null, []);
}

/// <summary>
/// Resolved Admin API connection target (server URL + optional bearer token).
/// </summary>
public sealed record ResolvedServerTarget(
    string? ProfileName,
    Uri BaseUri,
    string? BearerToken);

/// <summary>
/// Resolves operator home directory (<c>BLR_CU_HOME</c>), publisher signing key path (<c>BLR_CU_KEY_PATH</c>),
/// and saved server profiles (<c>config.json</c> + <c>BLR_CU_TOKEN</c>).
/// </summary>
public static class OperatorConfigStore
{
    public const string HomeEnvVar = "BLR_CU_HOME";
    public const string KeyPathEnvVar = "BLR_CU_KEY_PATH";
    public const string TokenEnvVar = "BLR_CU_TOKEN";
    public const string ServerEnvVar = "BLR_CU_SERVER";

    public const string DefaultHomeFolderName = ".blr-client-update";
    public const string DefaultKeyFileName = "publisher-key.json";
    public const string DefaultConfigFileName = "config.json";

    /// <summary>
    /// Resolves the operator home directory, honoring an explicit CLI override, <c>BLR_CU_HOME</c>,
    /// or <c>~/.blr-client-update</c>.
    /// </summary>
    public static string ResolveHomeDirectory(
        string? explicitHome = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitHome))
        {
            return Path.GetFullPath(explicitHome.Trim());
        }

        Func<string, string?> env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        string? fromEnv = env(HomeEnvVar);
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return Path.GetFullPath(fromEnv.Trim());
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            userProfile = Environment.CurrentDirectory;
        }

        return Path.GetFullPath(Path.Combine(userProfile, DefaultHomeFolderName));
    }

    /// <summary>
    /// Resolves the publisher Ed25519 key file path, honoring an explicit CLI override, <c>BLR_CU_KEY_PATH</c>,
    /// or <c>&lt;Home&gt;/publisher-key.json</c>.
    /// </summary>
    public static string ResolveKeyFilePath(
        string? explicitKeyPath = null,
        string? explicitHome = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitKeyPath))
        {
            return Path.GetFullPath(explicitKeyPath.Trim());
        }

        Func<string, string?> env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        string? fromEnv = env(KeyPathEnvVar);
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return Path.GetFullPath(fromEnv.Trim());
        }

        string homeDir = ResolveHomeDirectory(explicitHome, env);
        return Path.Combine(homeDir, DefaultKeyFileName);
    }

    /// <summary>
    /// Resolves the path to <c>&lt;Home&gt;/config.json</c>.
    /// </summary>
    public static string ResolveConfigFilePath(
        string? explicitHome = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        string homeDir = ResolveHomeDirectory(explicitHome, getEnvironmentVariable);
        return Path.Combine(homeDir, DefaultConfigFileName);
    }

    /// <summary>
    /// Ensures a directory exists and applies restrictive <c>0700</c> permissions on Unix platforms.
    /// </summary>
    public static void EnsureSecureDirectory(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        string fullDir = Path.GetFullPath(directoryPath);
        bool existed = Directory.Exists(fullDir);
        Directory.CreateDirectory(fullDir);

        if (!existed && !OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    fullDir,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
                // Best-effort directory permission hardening on filesystems that support chmod.
            }
        }
    }

    /// <summary>
    /// Loads <c>config.json</c> if present, or returns <see cref="OperatorConfigFile.Empty"/> when absent.
    /// </summary>
    public static OperatorConfigFile LoadConfig(string configFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configFilePath);
        if (!File.Exists(configFilePath))
        {
            return OperatorConfigFile.Empty;
        }

        string json = File.ReadAllText(configFilePath, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(json))
        {
            return OperatorConfigFile.Empty;
        }

        OperatorConfigFile? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<OperatorConfigFile>(json, ProtocolJson.Options);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Malformed operator config file '{configFilePath}': {ex.Message}", ex);
        }

        if (parsed is null)
        {
            return OperatorConfigFile.Empty;
        }

        return parsed with
        {
            Servers = parsed.Servers ?? []
        };
    }

    /// <summary>
    /// Atomically writes <paramref name="config"/> to <paramref name="configFilePath"/> with restrictive <c>0600</c> permissions on Unix.
    /// </summary>
    public static void SaveConfig(string configFilePath, OperatorConfigFile config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configFilePath);
        ArgumentNullException.ThrowIfNull(config);

        string fullPath = Path.GetFullPath(configFilePath);
        string? parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            EnsureSecureDirectory(parentDir);
        }

        OperatorConfigFile normalized = new(
            string.IsNullOrWhiteSpace(config.DefaultServer) ? null : config.DefaultServer.Trim(),
            config.Servers ?? []);

        string json = JsonSerializer.Serialize(normalized, ProtocolJson.IndentedOptions) + "\n";
        string tempPath = $"{fullPath}.{Guid.NewGuid():N}.partial";

        try
        {
            FileStream fs = !OperatingSystem.IsWindows()
                ? new FileStream(tempPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                })
                : new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);

            using (fs)
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup of temp config file.
                }
            }
        }
    }

    /// <summary>
    /// Adds or updates a named server profile inside <paramref name="existing"/> and returns the updated configuration.
    /// </summary>
    public static OperatorConfigFile UpsertServerProfile(
        OperatorConfigFile existing,
        string name,
        string rawAdminUrl,
        string token,
        bool makeDefault)
    {
        ArgumentNullException.ThrowIfNull(existing);

        string trimmedName = (name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            throw new CliUsageException("Server profile name must not be empty.");
        }

        if (trimmedName.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmedName.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new CliUsageException(
                $"Server profile name '{trimmedName}' must be a short alias (for example 'local' or 'prod'), not a URL.");
        }

        Uri validatedUri = ParseAdminServerUri(rawAdminUrl);
        string normalizedUrl = FormatBaseUrl(validatedUri);

        string trimmedToken = (token ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedToken))
        {
            throw new CliUsageException("Bearer token must not be empty. Pass --token <token> or set BLR_CU_TOKEN.");
        }

        var updatedList = new List<SavedServerProfile>();
        bool replaced = false;
        foreach (SavedServerProfile entry in existing.Servers ?? [])
        {
            if (string.Equals(entry.Name, trimmedName, StringComparison.OrdinalIgnoreCase))
            {
                updatedList.Add(new SavedServerProfile(trimmedName, normalizedUrl, trimmedToken));
                replaced = true;
            }
            else
            {
                updatedList.Add(entry);
            }
        }

        if (!replaced)
        {
            updatedList.Add(new SavedServerProfile(trimmedName, normalizedUrl, trimmedToken));
        }

        string? defaultServer = existing.DefaultServer;
        if (makeDefault || string.IsNullOrWhiteSpace(defaultServer))
        {
            defaultServer = trimmedName;
        }
        else if (string.Equals(defaultServer, trimmedName, StringComparison.OrdinalIgnoreCase))
        {
            defaultServer = trimmedName;
        }

        return new OperatorConfigFile(defaultServer, updatedList);
    }

    /// <summary>
    /// Resolves the Admin API base URL and bearer token from CLI options, environment variables, <c>config.json</c>,
    /// or an injected <see cref="HttpClient"/>.
    /// </summary>
    public static ResolvedServerTarget ResolveServerTarget(
        string? explicitServer,
        string? explicitToken,
        string? explicitHome = null,
        HttpClient? injectedHttpClient = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        Func<string, string?> env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        string configPath = ResolveConfigFilePath(explicitHome, env);
        OperatorConfigFile config = LoadConfig(configPath);
        IReadOnlyList<SavedServerProfile> profiles = config.Servers ?? [];

        string? serverInput = !string.IsNullOrWhiteSpace(explicitServer)
            ? explicitServer.Trim()
            : env(ServerEnvVar)?.Trim();

        string? resolvedProfileName = null;
        Uri? resolvedBaseUri = null;
        string? profileToken = null;

        if (!string.IsNullOrWhiteSpace(serverInput))
        {
            SavedServerProfile? byName = profiles.FirstOrDefault(
                p => string.Equals(p.Name, serverInput, StringComparison.OrdinalIgnoreCase));

            if (byName is not null)
            {
                resolvedProfileName = byName.Name;
                resolvedBaseUri = ParseAdminServerUri(byName.Url);
                profileToken = byName.Token;
            }
            else if (serverInput.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     serverInput.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                resolvedBaseUri = ParseAdminServerUri(serverInput);
                string normalizedInputUrl = FormatBaseUrl(resolvedBaseUri);
                SavedServerProfile? byUrl = profiles.FirstOrDefault(
                    p => TryFormatUrlOrNull(p.Url) is { } norm &&
                         string.Equals(norm, normalizedInputUrl, StringComparison.OrdinalIgnoreCase));
                if (byUrl is not null)
                {
                    resolvedProfileName = byUrl.Name;
                    profileToken = byUrl.Token;
                }
            }
            else
            {
                throw new CliUsageException(
                    $"Unknown saved server '{serverInput}' in '{configPath}', and value is not an http:// or https:// URL.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(config.DefaultServer))
        {
            SavedServerProfile? defaultProfile = profiles.FirstOrDefault(
                p => string.Equals(p.Name, config.DefaultServer, StringComparison.OrdinalIgnoreCase));

            if (defaultProfile is null)
            {
                throw new CliUsageException(
                    $"Default server '{config.DefaultServer}' in '{configPath}' was not found in the saved servers list.");
            }

            resolvedProfileName = defaultProfile.Name;
            resolvedBaseUri = ParseAdminServerUri(defaultProfile.Url);
            profileToken = defaultProfile.Token;
        }
        else if (profiles.Count == 1)
        {
            SavedServerProfile onlyProfile = profiles[0];
            resolvedProfileName = onlyProfile.Name;
            resolvedBaseUri = ParseAdminServerUri(onlyProfile.Url);
            profileToken = onlyProfile.Token;
        }
        else if (injectedHttpClient?.BaseAddress is { } clientBaseAddress)
        {
            resolvedBaseUri = clientBaseAddress;
        }
        else
        {
            throw new CliUsageException(
                "No Admin API server specified. Pass --server <url-or-name> or configure one with 'add-server <name> <admin-url> --token <token> --default'.");
        }

        string? effectiveToken = FirstNonEmpty(
            explicitToken,
            env(TokenEnvVar),
            profileToken);

        bool clientAlreadyHasBearer = string.Equals(
                                          injectedHttpClient?.DefaultRequestHeaders.Authorization?.Scheme,
                                          "Bearer",
                                          StringComparison.OrdinalIgnoreCase)
                                      && !string.IsNullOrWhiteSpace(injectedHttpClient?.DefaultRequestHeaders.Authorization?.Parameter);

        if (string.IsNullOrWhiteSpace(effectiveToken) && !clientAlreadyHasBearer)
        {
            throw new CliUsageException(
                "No Admin API bearer token provided. Pass --token <token>, set BLR_CU_TOKEN, or save a server profile with 'add-server'.");
        }

        return new ResolvedServerTarget(resolvedProfileName, resolvedBaseUri, effectiveToken);
    }

    /// <summary>
    /// Validates an absolute <c>http://</c> or <c>https://</c> Admin API URL without embedded user credentials.
    /// </summary>
    public static Uri ParseAdminServerUri(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            throw new CliUsageException("Server URL must not be empty.");
        }

        string trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new CliUsageException(
                $"Invalid Admin API URL '{rawUrl}'. Expected an absolute http:// or https:// URL (for example 'http://127.0.0.1:{BlrConstants.DefaultAdminPort}').");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new CliUsageException("Admin API URL must not embed credentials in userinfo.");
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new CliUsageException("Admin API base URL must not contain query parameters or fragments.");
        }

        return uri;
    }

    /// <summary>
    /// Formats a normalized base URL without a trailing slash for display and storage.
    /// </summary>
    public static string FormatBaseUrl(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        string leftPart = uri.GetLeftPart(UriPartial.Path);
        return leftPart.Length > 1 ? leftPart.TrimEnd('/') : leftPart;
    }

    private static string? TryFormatUrlOrNull(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        return FormatBaseUrl(uri);
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }
}
