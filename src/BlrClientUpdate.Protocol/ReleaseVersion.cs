using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// Validates, parses, and orders client release identifiers of the form
/// <c>v140-build-vMAJOR.MINOR.PATCH</c>, where each component is <c>0</c> or a
/// positive integer with no leading zeros. Existing <c>v140-build-v1.0.N</c>
/// labels remain valid. Order is major, then minor, then patch, so
/// <c>v140-build-v1.1.1</c> is newer than <c>v140-build-v1.0.38</c>.
/// </summary>
[JsonConverter(typeof(ReleaseVersionJsonConverter))]
public sealed partial class ReleaseVersion : IComparable<ReleaseVersion>, IComparable, IEquatable<ReleaseVersion>
{
    /// <summary>Canonical prefix preceding the dotted version.</summary>
    public const string Prefix = "v140-build-v";

    /// <summary>Canonical regular expression specification for valid client release versions.</summary>
    public const string Pattern = @"^v140-build-v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$";

    private ReleaseVersion(string value, int major, int minor, int patch)
    {
        Value = value;
        Major = major;
        Minor = minor;
        Patch = patch;
    }

    /// <summary>Full canonical version string (e.g. <c>v140-build-v1.1.1</c>).</summary>
    public string Value { get; }

    /// <summary>Major component.</summary>
    public int Major { get; }

    /// <summary>Minor component.</summary>
    public int Minor { get; }

    /// <summary>Patch component.</summary>
    public int Patch { get; }

    /// <summary>
    /// Patch component. Kept for callers that treated <c>v140-build-v1.0.N</c> as a single revision <c>N</c>.
    /// Ordering uses <see cref="Major"/>, <see cref="Minor"/>, and <see cref="Patch"/> together.
    /// </summary>
    public int Revision => Patch;

    [GeneratedRegex(@"^v140-build-v(?<major>0|[1-9][0-9]*)\.(?<minor>0|[1-9][0-9]*)\.(?<patch>0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex StrictVersionRegex();

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="value"/> matches <c>v140-build-vMAJOR.MINOR.PATCH</c> with no leading zeros.
    /// </summary>
    public static bool IsValid([NotNullWhen(true)] string? value)
        => TryParse(value, out _);

    /// <summary>
    /// Attempts to extract the patch component from <paramref name="value"/>.
    /// </summary>
    public static bool TryGetRevision([NotNullWhen(true)] string? value, out int revision)
    {
        revision = 0;
        if (!TryParse(value, out ReleaseVersion? parsed))
        {
            return false;
        }

        revision = parsed.Patch;
        return true;
    }

    /// <summary>
    /// Attempts to parse <paramref name="value"/> into a validated <see cref="ReleaseVersion"/>.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? value, [NotNullWhen(true)] out ReleaseVersion? result)
    {
        result = null;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        Match match = StrictVersionRegex().Match(value);
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups["major"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int major) ||
            !int.TryParse(match.Groups["minor"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int minor) ||
            !int.TryParse(match.Groups["patch"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int patch))
        {
            return false;
        }

        result = new ReleaseVersion(value, major, minor, patch);
        return true;
    }

    /// <summary>
    /// Parses <paramref name="value"/> into a <see cref="ReleaseVersion"/> or throws <see cref="FormatException"/>.
    /// </summary>
    public static ReleaseVersion Parse(string? value)
    {
        if (TryParse(value, out ReleaseVersion? parsed))
        {
            return parsed;
        }

        throw new FormatException(
            $"Invalid client release version '{value}'. Expected 'v140-build-vMAJOR.MINOR.PATCH' where each component is 0 or an integer without leading zeros.");
    }

    /// <summary>
    /// Creates a <see cref="ReleaseVersion"/> for the historical <c>v140-build-v1.0.N</c> sequence.
    /// </summary>
    public static ReleaseVersion FromRevision(int revision)
    {
        if (revision < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(revision), revision, "Release revision must be non-negative.");
        }

        return FromParts(1, 0, revision);
    }

    /// <summary>
    /// Creates a <see cref="ReleaseVersion"/> from major, minor, and patch components.
    /// </summary>
    public static ReleaseVersion FromParts(int major, int minor, int patch)
    {
        if (major < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(major), major, "Release major must be non-negative.");
        }

        if (minor < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minor), minor, "Release minor must be non-negative.");
        }

        if (patch < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(patch), patch, "Release patch must be non-negative.");
        }

        string value = string.Create(
            CultureInfo.InvariantCulture,
            $"{Prefix}{major}.{minor}.{patch}");
        return new ReleaseVersion(value, major, minor, patch);
    }

    /// <summary>
    /// Returns the next sequential version by incrementing the patch component.
    /// </summary>
    public ReleaseVersion Next() => FromParts(Major, Minor, checked(Patch + 1));

    /// <summary>
    /// Parses and compares two version strings by major, then minor, then patch.
    /// </summary>
    public static int Compare(string left, string right)
        => Parse(left).CompareTo(Parse(right));

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        int major = Major.CompareTo(other.Major);
        if (major != 0)
        {
            return major;
        }

        int minor = Minor.CompareTo(other.Minor);
        return minor != 0 ? minor : Patch.CompareTo(other.Patch);
    }

    int IComparable.CompareTo(object? obj)
    {
        if (obj is null)
        {
            return 1;
        }

        if (obj is ReleaseVersion other)
        {
            return CompareTo(other);
        }

        throw new ArgumentException($"Object must be of type {nameof(ReleaseVersion)}.", nameof(obj));
    }

    public bool Equals(ReleaseVersion? other)
        => other is not null && Major == other.Major && Minor == other.Minor && Patch == other.Patch;

    public override bool Equals(object? obj)
        => obj is ReleaseVersion other && Equals(other);

    public override int GetHashCode()
        => HashCode.Combine(Major, Minor, Patch);

    public override string ToString()
        => Value;

    public static bool operator ==(ReleaseVersion? left, ReleaseVersion? right)
        => Equals(left, right);

    public static bool operator !=(ReleaseVersion? left, ReleaseVersion? right)
        => !Equals(left, right);

    public static bool operator <(ReleaseVersion left, ReleaseVersion right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return left.CompareTo(right) < 0;
    }

    public static bool operator <=(ReleaseVersion left, ReleaseVersion right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return left.CompareTo(right) <= 0;
    }

    public static bool operator >(ReleaseVersion left, ReleaseVersion right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return left.CompareTo(right) > 0;
    }

    public static bool operator >=(ReleaseVersion left, ReleaseVersion right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return left.CompareTo(right) >= 0;
    }
}

/// <summary>
/// Serializes and deserializes <see cref="ReleaseVersion"/> as its canonical JSON string.
/// </summary>
public sealed class ReleaseVersionJsonConverter : JsonConverter<ReleaseVersion>
{
    public override ReleaseVersion? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? raw = reader.GetString();
        if (raw is null)
        {
            return null;
        }

        if (ReleaseVersion.TryParse(raw, out ReleaseVersion? parsed))
        {
            return parsed;
        }

        throw new JsonException($"Invalid release version '{raw}'.");
    }

    public override void Write(Utf8JsonWriter writer, ReleaseVersion value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.Value);
    }
}
