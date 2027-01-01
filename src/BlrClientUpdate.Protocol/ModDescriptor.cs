using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BlrClientUpdate.Protocol;

public sealed record ModFile(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256);

public sealed record ModMap(
    [property: JsonPropertyName("map")] string Map,
    [property: JsonPropertyName("entry")] string Entry,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("modes")] IReadOnlyList<string> Modes);

/// <summary>A map mod: the text that the publisher key signs. It names every file with its SHA-256.</summary>
public sealed record ModDescriptor(
    [property: JsonPropertyName("format")] int Format,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("game")] string Game,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("author")] string Author,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("maps")] IReadOnlyList<ModMap> Maps,
    [property: JsonPropertyName("files")] IReadOnlyList<ModFile> Files)
{
    [JsonIgnore]
    public long Size => Files.Sum(static f => f.Size);
}

/// <summary>The signed text and its signature, as <c>mod-push</c> writes them and <c>GET /mods</c> of the main server returns them.</summary>
public sealed record SignedMod(
    [property: JsonPropertyName("signed_mod")] string Text,
    [property: JsonPropertyName("signature")] SignatureBlock Signature)
{
    public static SignedMod Create(ModDescriptor mod, PublisherKeyFile key)
    {
        string text = JsonSerializer.Serialize(mod, ProtocolJson.CanonicalManifestOptions);
        RequireApprovedId(ModRules.Parse(text));
        return new SignedMod(text, Ed25519Signing.SignUtf8(text, key));
    }

    /// <summary>Checks the signature against the trusted keys, then the rules. Throws <see cref="ManifestVerificationException"/>.</summary>
    public ModDescriptor Verify(IReadOnlyCollection<string> trustedPublicKeys)
    {
        Ed25519Signing.VerifyUtf8AgainstTrustedKeys(Text, Signature, trustedPublicKeys);
        return RequireApprovedId(ModRules.Parse(Text));
    }

    private static ModDescriptor RequireApprovedId(ModDescriptor mod)
        => ModRules.IsCustom(mod.Id) ? throw new ManifestVerificationException($"The id of an approved mod cannot start with '{ModRules.CustomPrefix}'.") : mod;
}

/// <summary>What a map mod can contain. The main server has the same rules in <c>blr/mods.py</c>.</summary>
public static partial class ModRules
{
    public const int Format = 1;
    public const string MapKind = "map";
    public const string Game = "v1.40";
    public const string MapInfoFile = "FoxMapInfo.ini";
    public const long MaxFileBytes = 512L * 1024 * 1024;
    public const int MaxMaps = 10;
    public const string CustomPrefix = "local-";
    public const int MaxCustomFiles = 40;

    private static readonly HashSet<string> Modes = new(StringComparer.Ordinal)
    {
        "DM", "TDM", "KC", "CP", "TKOTH", "CTF", "CTDM", "SND", "LTS", "LMS", "EOTS", "PL", "OS"
    };

    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    /// <summary>A map that a player added. It has no signature, and only matches hosted by players can use it.</summary>
    public static bool IsCustom(string id) => id.StartsWith(CustomPrefix, StringComparison.Ordinal);

    /// <summary>The id of a custom map. It is the same for all players who have exactly these files.</summary>
    public static string CustomId(IEnumerable<ModFile> files)
        => CustomPrefix + Sha256Helper.ComputeHex(Encoding.UTF8.GetBytes(
            string.Join('\n', files.Select(static f => $"{f.Path}|{f.Size}|{f.Sha256}").Order(StringComparer.Ordinal))))[..32];

    public static bool IsMapFile(string name) => FilePattern().IsMatch(name);

    /// <summary>Reads a descriptor and checks every rule. Throws <see cref="ManifestVerificationException"/>.</summary>
    public static ModDescriptor Parse(string text)
    {
        ModDescriptor? mod;
        try
        {
            mod = JsonSerializer.Deserialize<ModDescriptor>(text, ProtocolJson.CanonicalManifestOptions);
        }
        catch (JsonException ex)
        {
            throw new ManifestVerificationException("The mod descriptor is not valid JSON.", ex);
        }

        return Check(mod);
    }

    /// <summary>Checks every rule. Throws <see cref="ManifestVerificationException"/>.</summary>
    public static ModDescriptor Check(ModDescriptor? mod)
    {
        Require(mod is not null && mod.Maps is not null && mod.Files is not null, "The mod descriptor is incomplete.");
        Require(mod.Format == Format && mod.Kind == MapKind && mod.Game == Game, "This launcher does not support this kind of mod.");
        Require(IsValidId(mod.Id), "A mod id has lowercase letters, digits, '-' and '_'.");
        Require(mod.Version is not null && VersionPattern().IsMatch(mod.Version), "A version has 1-20 letters, digits, '.', '+', '_' and '-'.");
        Require(IsText(mod.Name, 40) && IsText(mod.Author, 40), "The name and the author have 1-40 characters.");
        Require(mod.Description is "" || IsText(mod.Description, 300), "The description has at most 300 characters.");
        Require(mod.Maps.Count is > 0 and <= MaxMaps, $"A mod has 1-{MaxMaps} maps.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ModMap map in mod.Maps)
        {
            Require(map.Map is not null && MapPattern().IsMatch(map.Map) && map.Entry is not null && MapPattern().IsMatch(map.Entry),
                "A map name has 3-40 letters, digits and '_'.");
            Require(IsText(map.Name, 40), $"{map.Map}: the display name has 1-40 characters.");
            Require(map.Modes is { Count: > 0 } && map.Modes.All(Modes.Contains), $"{map.Map}: unknown or missing game modes.");
            Require(names.Add(map.Map), $"{map.Map} is in the mod two times.");
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ModFile file in mod.Files)
        {
            Require(file.Path is not null && FilePattern().IsMatch(file.Path) && paths.Add(file.Path), $"The file '{file.Path}' is not allowed.");
            string stem = System.IO.Path.GetFileNameWithoutExtension(file.Path);
            if (file.Path.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
            {
                Require(file.Path.Equals(MapInfoFile, StringComparison.OrdinalIgnoreCase), $"{file.Path}: a map cannot change settings of the game.");
            }
            else
            {
                Require(names.Any(n => stem.Contains(n, StringComparison.OrdinalIgnoreCase)), $"{file.Path}: the file name must contain the name of the map.");
            }

            Require(!stem.EndsWith("_SF", StringComparison.OrdinalIgnoreCase), $"{file.Path}: a map cannot contain a script package.");
            Require(Sha256Helper.IsValidHexSha256(file.Sha256) && file.Size is > 0 and <= MaxFileBytes, $"{file.Path}: bad size or SHA-256.");
        }

        Require(paths.Contains(MapInfoFile) && paths.Any(static p => p.EndsWith(".upk", StringComparison.OrdinalIgnoreCase)),
            $"A map needs {MapInfoFile} and at least one package.");
        if (IsCustom(mod.Id))
        {
            Require(mod.Id == CustomId(mod.Files), "The id is not the id of these files.");
            Require(mod.Files.Count <= MaxCustomFiles, $"A custom map has at most {MaxCustomFiles} files.");
            Require(mod.Maps.Select(static m => m.Name).Append(mod.Name).All(CustomNamePattern().IsMatch),
                "The name of a custom map has letters, digits, spaces and .,:'()!&+#-");
        }

        return mod;
    }

    private static bool IsText(string? value, int max)
        => value is { Length: > 0 } && value.Length <= max && value.Trim() == value && !value.Any(char.IsControl);

    private static void Require([DoesNotReturnIf(false)] bool ok, string message)
    {
        if (!ok)
        {
            throw new ManifestVerificationException(message);
        }
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,47}\z")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[0-9A-Za-z][0-9A-Za-z.+_-]{0,19}\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]{2,39}\z")]
    private static partial Regex MapPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,57}\.(upk|tfc|ini)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FilePattern();

    [GeneratedRegex(@"^[\p{L}\p{Nd}_ .,:'()!&+#-]+\z")]
    private static partial Regex CustomNamePattern();
}
