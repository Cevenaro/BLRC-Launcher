using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// Streaming and in-memory SHA-256 helpers producing lowercase 64-character hexadecimal digests.
/// </summary>
public static class Sha256Helper
{
    private const int DefaultBufferSize = 64 * 1024;

    /// <summary>Computes lowercase 64-char hex SHA-256 over <paramref name="data"/>.</summary>
    public static string ComputeHex(ReadOnlySpan<byte> data)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, digest);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>Computes lowercase 64-char hex SHA-256 over the UTF-8 encoding of <paramref name="text"/>.</summary>
    public static string ComputeUtf8Hex(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return ComputeHex(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>Computes lowercase 64-char hex SHA-256 from the current position of <paramref name="stream"/> to EOF.</summary>
    public static string ComputeStreamHex(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(stream, digest);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>Asynchronously computes lowercase 64-char hex SHA-256 from <paramref name="stream"/> to EOF.</summary>
    public static async Task<string> ComputeStreamHexAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// Streams <paramref name="filePath"/> with shared read access and returns its lowercase 64-char hex SHA-256.
    /// </summary>
    public static string ComputeFileHex(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            DefaultBufferSize,
            FileOptions.SequentialScan);
        return ComputeStreamHex(stream);
    }

    /// <summary>
    /// Asynchronously streams <paramref name="filePath"/> with shared read access and returns its lowercase 64-char hex SHA-256.
    /// </summary>
    public static async Task<string> ComputeFileHexAsync(string filePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            DefaultBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ComputeStreamHexAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates that <paramref name="value"/> is a 64-character hex SHA-256 digest
    /// (lowercase-only by default unless <paramref name="allowUppercase"/> is <see langword="true"/>).
    /// </summary>
    public static bool IsValidHexSha256([NotNullWhen(true)] string? value, bool allowUppercase = false)
    {
        if (value is not { Length: 64 })
        {
            return false;
        }

        foreach (char ch in value)
        {
            bool isDigit = ch is >= '0' and <= '9';
            bool isLower = ch is >= 'a' and <= 'f';
            bool isUpper = allowUppercase && ch is >= 'A' and <= 'F';
            if (!isDigit && !isLower && !isUpper)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Validates a 64-character hex SHA-256 string (case-insensitive) and returns its canonical lowercase form.
    /// </summary>
    public static string NormalizeHexSha256(string value)
    {
        if (!IsValidHexSha256(value, allowUppercase: true))
        {
            throw new FormatException($"Invalid SHA-256 hex digest '{value}'. Expected 64 hexadecimal characters.");
        }

        return value.ToLowerInvariant();
    }

    /// <summary>
    /// Performs a constant-time comparison of two 64-character hex SHA-256 strings (case-insensitive).
    /// </summary>
    public static bool FixedTimeEqualsHex(string? left, string? right)
    {
        if (!IsValidHexSha256(left, allowUppercase: true) || !IsValidHexSha256(right, allowUppercase: true))
        {
            return false;
        }

        Span<byte> leftBytes = stackalloc byte[32];
        Span<byte> rightBytes = stackalloc byte[32];
        Convert.FromHexString(left, leftBytes, out _, out _);
        Convert.FromHexString(right, rightBytes, out _, out _);
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
