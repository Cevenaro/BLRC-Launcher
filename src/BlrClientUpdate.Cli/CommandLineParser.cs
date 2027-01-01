namespace BlrClientUpdate.Cli;

/// <summary>
/// Thrown when CLI command-line arguments or required operator inputs are missing or invalid.
/// </summary>
public sealed class CliUsageException : Exception
{
    public CliUsageException(string message)
        : base(message)
    {
    }

    public CliUsageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Parsed command-line representation supporting positional arguments, <c>--flag</c> switches,
/// and <c>--option value</c> / <c>--option=value</c> arguments.
/// </summary>
public sealed class ParsedCommandLine
{
    private readonly Dictionary<string, string?> _options;

    private ParsedCommandLine(
        string? command,
        IReadOnlyList<string> positionals,
        Dictionary<string, string?> options,
        bool helpRequested,
        bool versionRequested)
    {
        Command = command;
        Positionals = positionals;
        _options = options;
        HelpRequested = helpRequested;
        VersionRequested = versionRequested;
    }

    public string? Command { get; }

    public IReadOnlyList<string> Positionals { get; }

    public bool HelpRequested { get; }

    public bool VersionRequested { get; }

    public bool HasFlag(string optionName)
        => _options.ContainsKey(optionName);

    public string? GetOption(string optionName)
        => _options.TryGetValue(optionName, out string? value) ? value : null;

    public string GetRequiredOption(string optionName, string usageHint)
    {
        string? value = GetOption(optionName);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new CliUsageException($"Missing required option {optionName}. {usageHint}".Trim());
        }

        return value;
    }

    public void EnsureAllowedOptions(string commandName, ReadOnlySpan<string> allowedOptions, int maxPositionals = 0)
    {
        foreach (string providedKey in _options.Keys)
        {
            if (providedKey is "--home")
            {
                continue;
            }

            bool allowed = false;
            for (int i = 0; i < allowedOptions.Length; i++)
            {
                if (string.Equals(providedKey, allowedOptions[i], StringComparison.Ordinal))
                {
                    allowed = true;
                    break;
                }
            }

            if (!allowed)
            {
                throw new CliUsageException($"Option '{providedKey}' is not supported by command '{commandName}'.");
            }
        }

        if (Positionals.Count > maxPositionals)
        {
            throw new CliUsageException(
                $"Unexpected argument '{Positionals[maxPositionals]}' for command '{commandName}'.");
        }
    }

    private static readonly HashSet<string> BooleanFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--force",
        "--default",
        "--enforce-ini",
        "--no-auto-ini",
        "--no-activate",
        "--check",
        "--help",
        "-h",
        "-?"
    };

    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--out",
        "--key",
        "--server",
        "--token",
        "--live",
        "--blr-ini",
        "--version",
        "--notes",
        "--home",
        "--folder",
        "--zip",
        "--id",
        "--name",
        "--author",
        "--description"
    };

    public static ParsedCommandLine Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? command = null;
        var positionals = new List<string>();
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        bool helpRequested = false;
        bool versionRequested = false;
        bool endOfOptions = false;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i] ?? string.Empty;

            if (!endOfOptions && arg == "--")
            {
                endOfOptions = true;
                continue;
            }

            if (!endOfOptions && (arg is "-h" or "-?" || string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase)))
            {
                helpRequested = true;
                continue;
            }

            if (!endOfOptions && args.Count == 1 && (arg is "-v" || string.Equals(arg, "--version", StringComparison.OrdinalIgnoreCase)))
            {
                versionRequested = true;
                continue;
            }

            if (!endOfOptions && arg.StartsWith("--", StringComparison.Ordinal))
            {
                string optName;
                string? inlineValue = null;
                int eqIdx = arg.IndexOf('=');
                if (eqIdx > 2)
                {
                    optName = arg[..eqIdx].ToLowerInvariant();
                    inlineValue = arg[(eqIdx + 1)..];
                }
                else
                {
                    optName = arg.ToLowerInvariant();
                }

                // "--version" is a value option on subcommands (e.g. build-envelope / push --version v140-build-v1.0.1).
                if (ValueOptions.Contains(optName))
                {
                    string value;
                    if (inlineValue is not null)
                    {
                        value = inlineValue;
                    }
                    else
                    {
                        if (i + 1 >= args.Count)
                        {
                            throw new CliUsageException($"Option '{optName}' requires a value.");
                        }

                        value = args[++i];
                    }

                    options[optName] = value;
                    continue;
                }

                if (BooleanFlags.Contains(optName))
                {
                    if (inlineValue is not null)
                    {
                        if (bool.TryParse(inlineValue, out bool parsedBool))
                        {
                            if (parsedBool)
                            {
                                options[optName] = "true";
                            }
                            else
                            {
                                options.Remove(optName);
                            }

                            continue;
                        }

                        throw new CliUsageException($"Flag '{optName}' does not take value '{inlineValue}'.");
                    }

                    options[optName] = "true";
                    continue;
                }

                throw new CliUsageException($"Unknown option '{optName}'. Run with '--help' for usage.");
            }

            if (!endOfOptions && arg.Length > 1 && arg[0] == '-')
            {
                throw new CliUsageException($"Unknown option '{arg}'. Run with '--help' for usage.");
            }

            if (command is null)
            {
                command = arg.ToLowerInvariant();
            }
            else
            {
                positionals.Add(arg);
            }
        }

        return new ParsedCommandLine(command, positionals, options, helpRequested, versionRequested);
    }
}
