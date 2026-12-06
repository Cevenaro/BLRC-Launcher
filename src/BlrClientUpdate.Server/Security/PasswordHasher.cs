using System.Security.Cryptography;

namespace BlrClientUpdate.Server.Security;

/// <summary>
/// PBKDF2-SHA256 password hashing and CSPRNG secret generation for owner sessions, setup codes, and bearer tokens.
/// </summary>
public static class PasswordHasher
{
    public const int SaltByteLength = 16;
    public const int DerivedKeyByteLength = 32;
    public const int DefaultIterations = 210_000;
    public const int MinimumPasswordLength = 10;

    private const string SetupCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private static readonly byte[] DummySalt = RandomNumberGenerator.GetBytes(SaltByteLength);
    private static readonly byte[] DummyHash = Rfc2898DeriveBytes.Pbkdf2(
        "dummy-blr-cu-password-placeholder",
        DummySalt,
        DefaultIterations,
        HashAlgorithmName.SHA256,
        DerivedKeyByteLength);

    public static (string SaltBase64, string HashBase64, int Iterations) HashPassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        byte[] salt = RandomNumberGenerator.GetBytes(SaltByteLength);
        byte[] derived = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            DefaultIterations,
            HashAlgorithmName.SHA256,
            DerivedKeyByteLength);

        return (Convert.ToBase64String(salt), Convert.ToBase64String(derived), DefaultIterations);
    }

    public static bool VerifyPassword(string password, string? saltBase64, string? hashBase64, int iterations)
    {
        if (password is null ||
            string.IsNullOrWhiteSpace(saltBase64) ||
            string.IsNullOrWhiteSpace(hashBase64) ||
            iterations < 10_000)
        {
            PerformDummyVerify(password ?? string.Empty);
            return false;
        }

        byte[] salt;
        byte[] expectedHash;
        try
        {
            salt = Convert.FromBase64String(saltBase64);
            expectedHash = Convert.FromBase64String(hashBase64);
        }
        catch (FormatException)
        {
            PerformDummyVerify(password);
            return false;
        }

        if (salt.Length == 0 || expectedHash.Length != DerivedKeyByteLength)
        {
            PerformDummyVerify(password);
            return false;
        }

        byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            expectedHash.Length);

        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    public static void PerformDummyVerify(string password)
    {
        byte[] computed = Rfc2898DeriveBytes.Pbkdf2(
            password,
            DummySalt,
            DefaultIterations,
            HashAlgorithmName.SHA256,
            DerivedKeyByteLength);
        _ = CryptographicOperations.FixedTimeEquals(computed, DummyHash);
    }

    /// <summary>Generates an 8-character alphanumeric setup code from an unambiguous CSPRNG alphabet.</summary>
    public static string GenerateSetupCode()
    {
        return RandomNumberGenerator.GetString(SetupCodeAlphabet, 8);
    }

    /// <summary>Generates a 256-bit random session cookie secret.</summary>
    public static string GenerateSessionSecret()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexStringLower(bytes);
    }

    /// <summary>Generates a <c>blrcu_&lt;random&gt;</c> bearer API token with 192 bits of entropy.</summary>
    public static string GenerateApiBearerToken()
    {
        Span<byte> bytes = stackalloc byte[24];
        RandomNumberGenerator.Fill(bytes);
        return $"blrcu_{Convert.ToHexStringLower(bytes)}";
    }

    /// <summary>Generates a short 16-hex-character identifier for publisher keys and token records.</summary>
    public static string GenerateShortId()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexStringLower(bytes);
    }
}
