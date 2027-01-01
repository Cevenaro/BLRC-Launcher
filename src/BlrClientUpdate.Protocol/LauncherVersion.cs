using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// Version of the launcher program: <c>MAJOR.MINOR.PATCH</c>, or <c>MAJOR.MINOR.PATCH-beta.N</c> for a beta build.
/// A beta is older than the final version with the same numbers. Client releases use <see cref="ReleaseVersion"/>.
/// </summary>
public sealed partial record LauncherVersion(int Major, int Minor, int Patch, int? Beta) : IComparable<LauncherVersion>
{
    public bool IsBeta => Beta is not null;

    /// <summary>Text for players, such as <c>v1.1.0 BETA</c>, <c>v1.1.0 BETA 2</c> or <c>v1.1.0</c>.</summary>
    public string DisplayText => Beta switch
    {
        null => $"v{Major}.{Minor}.{Patch}",
        1 => $"v{Major}.{Minor}.{Patch} BETA",
        _ => $"v{Major}.{Minor}.{Patch} BETA {Beta}"
    };

    [GeneratedRegex(@"^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})(-beta\.([1-9][0-9]{0,8}))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    public static bool TryParse([NotNullWhen(true)] string? text, [NotNullWhen(true)] out LauncherVersion? version)
    {
        Match match = VersionRegex().Match(text ?? string.Empty);
        version = match.Success
            ? new LauncherVersion(Number(1), Number(2), Number(3), match.Groups[5].Success ? Number(5) : null)
            : null;
        return version is not null;

        int Number(int group) => int.Parse(match.Groups[group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    public static LauncherVersion Parse(string? text)
        => TryParse(text, out LauncherVersion? version)
            ? version
            : throw new FormatException($"Invalid launcher version '{text}'. Expected '1.1.0' or '1.1.0-beta.1'.");

    public int CompareTo(LauncherVersion? other)
        => other is null
            ? 1
            : (Major, Minor, Patch, Beta ?? int.MaxValue).CompareTo((other.Major, other.Minor, other.Patch, other.Beta ?? int.MaxValue));

    public override string ToString() => $"{Major}.{Minor}.{Patch}{(Beta is null ? string.Empty : $"-beta.{Beta}")}";
}
