using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// Validates, parses, and orders client release identifiers of the form <c>v140-build-v1.0.N</c>,
/// where <c>N</c> is <c>0</c> or a positive integer with no leading zeros.
/// </summary>
[JsonConverter(typeof(ReleaseVersionJsonConverter))]
public sealed partial class ReleaseVersion : IComparable<ReleaseVersion>, IComparable, IEquatable<ReleaseVersion>
{
    /// <summary>Canonical prefix preceding the monotonic integer revision <c>N</c>.</summary>
    public const string Prefix = "v140-build-v1.0.";

    /// <summary>Canonical regular expression specification for valid client release versions.</summary>
    public const string Pattern = @"^v140-build-v1\.0\.(0|[1-9]\d*)$";

    private ReleaseVersion(string value, int revision)
    {
        Value = value;
        Revision = revision;
    }

    /// <summary>Full canonical version string (e.g. <c>v140-build-v1.0.1</c>).</summary>
    public string Value { get; }

    /// <summary>Monotonic non-negative integer revision <c>N</c>.</summary>
    public int Revision { get; }

    [GeneratedRegex(@"^v140-build-v1\.0\.(?<n>0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex StrictVersionRegex();

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="value"/> matches <c>v140-build-v1.0.N</c> with no leading zeros.
    /// </summary>
    public static bool IsValid([NotNullWhen(true)] string? value)
        => TryGetRevision(value, out _);

    /// <summary>
    /// Attempts to extract the non-negative integer revision <c>N</c> from <paramref name="value"/>.
    /// </summary>
    public static bool TryGetRevision([NotNullWhen(true)] string? value, out int revision)
    {
        revision = 0;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        Match match = StrictVersionRegex().Match(value);
        if (!match.Success)
        {
            return false;
        }

        return int.TryParse(match.Groups["n"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out revision);
    }

    /// <summary>
    /// Attempts to parse <paramref name="value"/> into a validated <see cref="ReleaseVersion"/>.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? value, [NotNullWhen(true)] out ReleaseVersion? result)
    {
        if (TryGetRevision(value, out int revision))
        {
            result = new ReleaseVersion(value, revision);
            return true;
        }

        result = null;
        return false;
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
            $"Invalid client release version '{value}'. Expected 'v140-build-v1.0.N' where N is 0 or an integer without leading zeros.");
    }

    /// <summary>
    /// Creates a <see cref="ReleaseVersion"/> for non-negative integer revision <paramref name="revision"/>.
    /// </summary>
    public static ReleaseVersion FromRevision(int revision)
    {
        if (revision < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(revision), revision, "Release revision must be non-negative.");
        }

        return new ReleaseVersion($"{Prefix}{revision.ToString(CultureInfo.InvariantCulture)}", revision);
    }

    /// <summary>
    /// Returns the next sequential version (<c>N + 1</c>).
    /// </summary>
    public ReleaseVersion Next() => FromRevision(checked(Revision + 1));

    /// <summary>
    /// Parses and compares two version strings by numeric revision <c>N</c>.
    /// </summary>
    public static int Compare(string left, string right)
        => Parse(left).CompareTo(Parse(right));

    public int CompareTo(ReleaseVersion? other)
        => other is null ? 1 : Revision.CompareTo(other.Revision);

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
        => other is not null && Revision == other.Revision;

    public override bool Equals(object? obj)
        => obj is ReleaseVersion other && Equals(other);

    public override int GetHashCode()
        => Revision.GetHashCode();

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
