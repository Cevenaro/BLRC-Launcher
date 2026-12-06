using System.Globalization;
using System.Net;
using System.Net.Sockets;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Server.Configuration;

/// <summary>
/// Runtime configuration for <c>BlrClientUpdate.Server</c> resolved from <see cref="IConfiguration"/>
/// and <c>BLR_CU_*</c> environment variables.
/// </summary>
public sealed class ServerOptions
{
    public const string SessionCookieName = "blr_cu_session";
    public const string TestSurfaceHeaderName = "X-Test-Surface";

    public const long DefaultMaxJsonBodyBytes = 4L * 1024 * 1024;
    public const long MaxBlobUploadBytes = 256L * 1024 * 1024;

    public required string DataDir { get; init; }
    public required int AdminPort { get; init; }
    public required int PublicPort { get; init; }
    public required string BindHost { get; init; }
    public required bool SinglePortTestMode { get; init; }
    public required string? BootstrapSetupCode { get; init; }
    public required int PublicRateLimitPerMinute { get; init; }
    public required int AuthRateLimitPerMinute { get; init; }
    public required IReadOnlyList<IPNetwork> TrustedProxies { get; init; }
    public required IReadOnlyList<IPNetwork> AdminAllowedIps { get; init; }

    public static ServerOptions FromConfiguration(IConfiguration configuration, IWebHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        string? configuredDataDir = ReadSetting(configuration, "BLR_CU_DATA_DIR");
        string resolvedDataDir;
        if (!string.IsNullOrWhiteSpace(configuredDataDir))
        {
            resolvedDataDir = Path.GetFullPath(configuredDataDir.Trim());
        }
        else if (!OperatingSystem.IsWindows() && Directory.Exists("/data"))
        {
            resolvedDataDir = "/data";
        }
        else
        {
            resolvedDataDir = Path.GetFullPath(Path.Combine(environment.ContentRootPath, "data"));
        }

        int adminPort = ReadInt(configuration, "BLR_CU_ADMIN_PORT", BlrConstants.DefaultAdminPort, min: 0, max: 65535);
        int publicPort = ReadInt(configuration, "BLR_CU_PUBLIC_PORT", BlrConstants.DefaultPublicPort, min: 0, max: 65535);
        string bindHost = ReadSetting(configuration, "BLR_CU_BIND_HOST") ?? "127.0.0.1";
        bool singlePortTestMode = ReadBool(configuration, "BLR_CU_SINGLE_PORT_TEST_MODE", defaultValue: false);
        string? bootstrapCode = ReadSetting(configuration, "BLR_CU_BOOTSTRAP_SETUP_CODE");
        if (string.IsNullOrWhiteSpace(bootstrapCode))
        {
            bootstrapCode = null;
        }

        int publicRateLimit = ReadInt(configuration, "BLR_CU_PUBLIC_RATE_LIMIT_PER_MIN", defaultValue: 600, min: 1, max: 100_000);
        int authRateLimit = ReadInt(configuration, "BLR_CU_AUTH_RATE_LIMIT_PER_MIN", defaultValue: 20, min: 1, max: 10_000);

        IPNetwork[] defaultTrustedProxies =
        [
            new IPNetwork(IPAddress.Loopback, 32),
            new IPNetwork(IPAddress.IPv6Loopback, 128)
        ];

        string? rawProxies = ReadSetting(configuration, "BLR_CU_TRUSTED_PROXIES");
        IReadOnlyList<IPNetwork> trustedProxies = ParseNetworks(
            rawProxies,
            defaults: defaultTrustedProxies,
            throwOnInvalid: false,
            settingName: "BLR_CU_TRUSTED_PROXIES");

        string? rawAdminAllowedIps = ReadSetting(configuration, "BLR_CU_ADMIN_ALLOWED_IPS");
        IReadOnlyList<IPNetwork> adminAllowedIps = ParseNetworks(
            rawAdminAllowedIps,
            defaults: null,
            throwOnInvalid: true,
            settingName: "BLR_CU_ADMIN_ALLOWED_IPS");

        return new ServerOptions
        {
            DataDir = resolvedDataDir,
            AdminPort = adminPort,
            PublicPort = publicPort,
            BindHost = bindHost.Trim(),
            SinglePortTestMode = singlePortTestMode,
            BootstrapSetupCode = bootstrapCode?.Trim(),
            PublicRateLimitPerMinute = publicRateLimit,
            AuthRateLimitPerMinute = authRateLimit,
            TrustedProxies = trustedProxies,
            AdminAllowedIps = adminAllowedIps
        };
    }

    /// <summary>
    /// Evaluates whether a raw socket <paramref name="remoteIp"/> is permitted to access the Admin surface.
    /// When <see cref="AdminAllowedIps"/> is empty (local development default), all clients are permitted.
    /// When at least one entry is configured, <c>null</c> is denied (fail-closed) and IPv4-mapped IPv6 addresses
    /// are normalized to IPv4 before CIDR matching.
    /// </summary>
    public bool IsAdminIpAllowed(IPAddress? remoteIp)
    {
        if (AdminAllowedIps.Count == 0)
        {
            return true;
        }

        if (remoteIp is null)
        {
            return false;
        }

        return MatchesAnyNetwork(remoteIp, AdminAllowedIps);
    }

    public static IPAddress NormalizeIpAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
        {
            return new IPAddress(address.GetAddressBytes());
        }

        return address;
    }

    public static bool MatchesAnyNetwork(IPAddress? address, IReadOnlyList<IPNetwork> networks)
    {
        if (address is null || networks.Count == 0)
        {
            return false;
        }

        IPAddress normalized = NormalizeIpAddress(address);
        for (int i = 0; i < networks.Count; i++)
        {
            if (networks[i].Contains(normalized))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryParseNetwork(string? raw, out IPNetwork network)
    {
        network = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        int slashIndex = trimmed.IndexOf('/');
        if (slashIndex < 0)
        {
            if (!IPAddress.TryParse(trimmed, out IPAddress? singleIp))
            {
                return false;
            }

            IPAddress normalized = NormalizeIpAddress(singleIp);
            int hostPrefix = normalized.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            network = new IPNetwork(normalized, hostPrefix);
            return true;
        }

        string ipPart = trimmed[..slashIndex].Trim();
        string prefixPart = trimmed[(slashIndex + 1)..].Trim();
        if (prefixPart.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        if (!IPAddress.TryParse(ipPart, out IPAddress? parsedIp))
        {
            return false;
        }

        if (!int.TryParse(prefixPart, NumberStyles.None, CultureInfo.InvariantCulture, out int prefixLength))
        {
            return false;
        }

        if (parsedIp.IsIPv4MappedToIPv6 && prefixLength is >= 96 and <= 128)
        {
            parsedIp = parsedIp.MapToIPv4();
            prefixLength -= 96;
        }
        else if (parsedIp.AddressFamily == AddressFamily.InterNetworkV6 && parsedIp.ScopeId != 0)
        {
            parsedIp = new IPAddress(parsedIp.GetAddressBytes());
        }

        int maxPrefix = parsedIp.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefixLength < 0 || prefixLength > maxPrefix)
        {
            return false;
        }

        byte[] bytes = parsedIp.GetAddressBytes();
        int fullBytes = prefixLength / 8;
        int remainingBits = prefixLength % 8;
        if (fullBytes < bytes.Length)
        {
            if (remainingBits > 0)
            {
                byte mask = (byte)(0xFF << (8 - remainingBits));
                bytes[fullBytes] &= mask;
                fullBytes++;
            }

            for (int i = fullBytes; i < bytes.Length; i++)
            {
                bytes[i] = 0;
            }
        }

        network = new IPNetwork(new IPAddress(bytes), prefixLength);
        return true;
    }

    public static IReadOnlyList<IPNetwork> ParseNetworks(
        string? raw,
        IEnumerable<IPNetwork>? defaults = null,
        bool throwOnInvalid = false,
        string? settingName = null)
    {
        var result = new List<IPNetwork>();
        var seen = new HashSet<IPNetwork>();

        if (defaults is not null)
        {
            foreach (IPNetwork item in defaults)
            {
                if (seen.Add(item))
                {
                    result.Add(item);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (TryParseNetwork(part, out IPNetwork parsed))
                {
                    if (seen.Add(parsed))
                    {
                        result.Add(parsed);
                    }
                }
                else if (throwOnInvalid)
                {
                    string label = string.IsNullOrWhiteSpace(settingName) ? "IP network list" : settingName;
                    throw new InvalidOperationException($"Invalid IP address or CIDR entry '{part}' in {label}.");
                }
            }
        }

        return result;
    }

    public IPAddress ResolveBindAddress()
    {
        if (string.IsNullOrWhiteSpace(BindHost) || BindHost is "0.0.0.0" or "*")
        {
            return IPAddress.Any;
        }

        if (BindHost is "::" or "[::]")
        {
            return IPAddress.IPv6Any;
        }

        if (string.Equals(BindHost, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Loopback;
        }

        if (IPAddress.TryParse(BindHost, out IPAddress? parsed))
        {
            return parsed;
        }

        throw new InvalidOperationException($"Invalid BLR_CU_BIND_HOST '{BindHost}'. Expected an IP address, 'localhost', or '0.0.0.0'.");
    }

    private static string? ReadSetting(IConfiguration configuration, string key)
    {
        string? value = configuration[key];
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }

        return Environment.GetEnvironmentVariable(key);
    }

    private static int ReadInt(IConfiguration configuration, string key, int defaultValue, int min, int max)
    {
        string? raw = ReadSetting(configuration, key);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        if (int.TryParse(raw.Trim(), out int value) && value >= min && value <= max)
        {
            return value;
        }

        return defaultValue;
    }

    private static bool ReadBool(IConfiguration configuration, string key, bool defaultValue)
    {
        string? raw = ReadSetting(configuration, key);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        string trimmed = raw.Trim();
        return trimmed is "1" ||
               string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase);
    }
}
