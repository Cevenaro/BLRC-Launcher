using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// On-disk JSON representation of a local Ed25519 publisher signing keypair
/// (<c>~/.blr-client-update/publisher-key.json</c>).
/// </summary>
public sealed record PublisherKeyFile(
    [property: JsonPropertyName("alg")] string Alg,
    [property: JsonPropertyName("public_key")] string PublicKey,
    [property: JsonPropertyName("private_key")] string PrivateKey,
    [property: JsonPropertyName("fingerprint")] string Fingerprint,
    [property: JsonPropertyName("created_at")] string CreatedAt);

/// <summary>
/// Pure managed Ed25519 key generation, fingerprinting, UTF-8 manifest signing, and signature verification
/// backed by <see cref="Ed25519Signer"/> (<c>BouncyCastle.Cryptography</c>).
/// </summary>
public static class Ed25519Signing
{
    public const int PublicKeyByteLength = 32;
    public const int PrivateKeySeedByteLength = 32;
    public const int SignatureByteLength = 64;

    private static readonly SearchValues<char> WhitespaceChars = SearchValues.Create(" \t\r\n");

    /// <summary>
    /// Generates a fresh 32-byte Ed25519 seed and public key using the OS CSPRNG.
    /// </summary>
    public static PublisherKeyFile GenerateKeyPair(DateTimeOffset? createdAt = null)
    {
        Span<byte> seed = stackalloc byte[PrivateKeySeedByteLength];
        RandomNumberGenerator.Fill(seed);
        try
        {
            return FromPrivateKeySeed(seed, createdAt);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>
    /// Constructs a validated <see cref="PublisherKeyFile"/> from a raw 32-byte Ed25519 seed.
    /// </summary>
    public static PublisherKeyFile FromPrivateKeySeed(ReadOnlySpan<byte> privateKeySeed, DateTimeOffset? createdAt = null)
    {
        if (privateKeySeed.Length != PrivateKeySeedByteLength)
        {
            throw new SignatureVerificationException(
                $"Ed25519 private key seed must be {PrivateKeySeedByteLength} bytes, got {privateKeySeed.Length}.");
        }

        byte[] seedCopy = privateKeySeed.ToArray();
        try
        {
            var privateParams = new Ed25519PrivateKeyParameters(seedCopy, 0);
            byte[] rawPublicKey = privateParams.GeneratePublicKey().GetEncoded();
            string publicKeyB64 = Convert.ToBase64String(rawPublicKey);
            string privateKeyB64 = Convert.ToBase64String(seedCopy);
            string fingerprint = ComputeFingerprint(rawPublicKey);
            string timestamp = (createdAt ?? DateTimeOffset.UtcNow)
                .ToUniversalTime()
                .ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

            return new PublisherKeyFile(
                BlrConstants.SigningAlgorithm,
                publicKeyB64,
                privateKeyB64,
                fingerprint,
                timestamp);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seedCopy);
        }
    }

    /// <summary>
    /// Reconstructs a <see cref="PublisherKeyFile"/> from a Base64-encoded 32-byte Ed25519 seed.
    /// </summary>
    public static PublisherKeyFile FromPrivateKeyBase64(string privateKeyBase64, DateTimeOffset? createdAt = null)
    {
        byte[] seed = DecodeStrictBase64(privateKeyBase64, PrivateKeySeedByteLength, "Ed25519 private key");
        try
        {
            return FromPrivateKeySeed(seed, createdAt);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>
    /// Validates that <paramref name="keyFile"/> has <c>alg == "ed25519"</c> and consistent seed, public key, and fingerprint.
    /// </summary>
    public static PublisherKeyFile ValidateKeyFile(PublisherKeyFile? keyFile)
    {
        if (keyFile is null)
        {
            throw new SignatureVerificationException("Publisher key file is null.");
        }

        if (!string.Equals(keyFile.Alg, BlrConstants.SigningAlgorithm, StringComparison.Ordinal))
        {
            throw new SignatureVerificationException(
                $"Unsupported key algorithm '{keyFile.Alg}'. Expected '{BlrConstants.SigningAlgorithm}'.");
        }

        if (string.IsNullOrWhiteSpace(keyFile.CreatedAt))
        {
            throw new SignatureVerificationException("Publisher key file is missing created_at.");
        }

        PublisherKeyFile derived = FromPrivateKeyBase64(keyFile.PrivateKey);
        byte[] providedPublic = DecodePublicKeyBase64(keyFile.PublicKey);
        byte[] derivedPublic = DecodePublicKeyBase64(derived.PublicKey);

        if (!CryptographicOperations.FixedTimeEquals(providedPublic, derivedPublic))
        {
            throw new SignatureVerificationException(
                "Publisher key file public_key does not match the Ed25519 seed in private_key.");
        }

        if (!string.Equals(keyFile.Fingerprint, derived.Fingerprint, StringComparison.Ordinal))
        {
            throw new SignatureVerificationException(
                $"Publisher key file fingerprint '{keyFile.Fingerprint}' does not match computed '{derived.Fingerprint}'.");
        }

        return keyFile with { PublicKey = derived.PublicKey };
    }

    /// <summary>Serializes a validated <see cref="PublisherKeyFile"/> to indented UTF-8 JSON.</summary>
    public static string SerializeKeyFile(PublisherKeyFile keyFile)
    {
        PublisherKeyFile validated = ValidateKeyFile(keyFile);
        return JsonSerializer.Serialize(validated, ProtocolJson.IndentedOptions) + "\n";
    }

    /// <summary>Parses and validates a <see cref="PublisherKeyFile"/> from UTF-8 JSON text.</summary>
    public static PublisherKeyFile ParseKeyFile(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new SignatureVerificationException("Publisher key JSON must not be empty.");
        }

        PublisherKeyFile? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<PublisherKeyFile>(json, ProtocolJson.Options);
        }
        catch (JsonException ex)
        {
            throw new SignatureVerificationException($"Malformed publisher key JSON: {ex.Message}", ex);
        }

        return ValidateKeyFile(parsed);
    }

    /// <summary>
    /// Atomically writes <paramref name="keyFile"/> to <paramref name="filePath"/> (setting <c>0600</c> permissions on Unix).
    /// </summary>
    public static void SaveKeyFile(string filePath, PublisherKeyFile keyFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string content = SerializeKeyFile(keyFile);
        string fullPath = Path.GetFullPath(filePath);
        string? parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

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
                writer.Write(content);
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
                    // Best-effort cleanup of temp key file.
                }
            }
        }
    }

    /// <summary>Loads and validates a <see cref="PublisherKeyFile"/> from <paramref name="filePath"/>.</summary>
    public static PublisherKeyFile LoadKeyFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"Publisher key file not found at '{filePath}'.", filePath);
        }

        string json = File.ReadAllText(filePath, Encoding.UTF8);
        return ParseKeyFile(json);
    }

    /// <summary>
    /// Computes the publisher key fingerprint (<c>xxxx:xxxx:...:xxxx</c>) from the first 16 bytes
    /// of SHA-256 over the raw 32-byte Ed25519 public key.
    /// </summary>
    public static string ComputeFingerprint(ReadOnlySpan<byte> rawPublicKey)
    {
        if (rawPublicKey.Length != PublicKeyByteLength)
        {
            throw new SignatureVerificationException(
                $"Ed25519 public key must be {PublicKeyByteLength} bytes, got {rawPublicKey.Length}.");
        }

        Span<byte> sha = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(rawPublicKey, sha);
        string hex32 = Convert.ToHexStringLower(sha[..16]);

        return string.Create(39, hex32, static (dest, src) =>
        {
            int srcIdx = 0;
            int dstIdx = 0;
            for (int group = 0; group < 8; group++)
            {
                if (group > 0)
                {
                    dest[dstIdx++] = ':';
                }

                src.AsSpan(srcIdx, 4).CopyTo(dest.Slice(dstIdx, 4));
                srcIdx += 4;
                dstIdx += 4;
            }
        });
    }

    /// <summary>
    /// Validates a Base64-encoded 32-byte Ed25519 public key and returns its <c>xxxx:xxxx:...</c> fingerprint.
    /// </summary>
    public static string ComputeFingerprintFromBase64(string publicKeyBase64)
        => ComputeFingerprint(DecodePublicKeyBase64(publicKeyBase64));

    /// <summary>
    /// Strictly decodes a Base64-encoded 32-byte Ed25519 public key or throws <see cref="SignatureVerificationException"/>.
    /// </summary>
    public static byte[] DecodePublicKeyBase64(string? publicKeyBase64)
        => DecodeStrictBase64(publicKeyBase64, PublicKeyByteLength, "Ed25519 public key");

    /// <summary>
    /// Non-throwing validation and decoding for a Base64-encoded 32-byte Ed25519 public key.
    /// </summary>
    public static bool TryDecodePublicKeyBase64(
        string? publicKeyBase64,
        [NotNullWhen(true)] out byte[]? rawPublicKey,
        [NotNullWhen(false)] out string? error)
    {
        try
        {
            rawPublicKey = DecodePublicKeyBase64(publicKeyBase64);
            error = null;
            return true;
        }
        catch (SignatureVerificationException ex)
        {
            rawPublicKey = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Signs exact <paramref name="message"/> bytes using a 32-byte Ed25519 private key seed, returning the 64-byte signature.
    /// </summary>
    public static byte[] SignBytes(ReadOnlySpan<byte> message, ReadOnlySpan<byte> privateKeySeed)
    {
        if (privateKeySeed.Length != PrivateKeySeedByteLength)
        {
            throw new SignatureVerificationException(
                $"Ed25519 private key seed must be {PrivateKeySeedByteLength} bytes, got {privateKeySeed.Length}.");
        }

        byte[] seedCopy = privateKeySeed.ToArray();
        byte[] messageArray = message.ToArray();
        try
        {
            var privateParams = new Ed25519PrivateKeyParameters(seedCopy, 0);
            var signer = new Ed25519Signer();
            signer.Init(forSigning: true, privateParams);
            signer.BlockUpdate(messageArray, 0, messageArray.Length);
            return signer.GenerateSignature();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seedCopy);
        }
    }

    /// <summary>
    /// Signs exact <paramref name="message"/> bytes using a Base64 32-byte Ed25519 seed and returns a Base64 64-byte signature.
    /// </summary>
    public static string SignBytesBase64(ReadOnlySpan<byte> message, string privateKeyBase64)
    {
        byte[] seed = DecodeStrictBase64(privateKeyBase64, PrivateKeySeedByteLength, "Ed25519 private key");
        try
        {
            return Convert.ToBase64String(SignBytes(message, seed));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>
    /// Signs the exact UTF-8 byte sequence of <paramref name="exactUtf8Text"/> using <paramref name="keyFile"/>
    /// and returns a complete <see cref="SignatureBlock"/>.
    /// </summary>
    public static SignatureBlock SignUtf8(string exactUtf8Text, PublisherKeyFile keyFile)
    {
        ArgumentNullException.ThrowIfNull(exactUtf8Text);
        PublisherKeyFile validated = ValidateKeyFile(keyFile);
        byte[] utf8Bytes = Encoding.UTF8.GetBytes(exactUtf8Text);
        string sigBase64 = SignBytesBase64(utf8Bytes, validated.PrivateKey);

        return new SignatureBlock(
            BlrConstants.SigningAlgorithm,
            validated.PublicKey,
            sigBase64,
            validated.Fingerprint);
    }

    /// <summary>
    /// Signs the exact UTF-8 byte sequence of <paramref name="exactUtf8Text"/> using a Base64 32-byte Ed25519 seed.
    /// </summary>
    public static SignatureBlock SignUtf8(string exactUtf8Text, string privateKeyBase64)
    {
        ArgumentNullException.ThrowIfNull(exactUtf8Text);
        PublisherKeyFile derived = FromPrivateKeyBase64(privateKeyBase64);
        return SignUtf8(exactUtf8Text, derived);
    }

    /// <summary>
    /// Verifies a raw 64-byte Ed25519 <paramref name="signature"/> over exact <paramref name="message"/> bytes
    /// against a raw 32-byte <paramref name="publicKey"/>.
    /// </summary>
    public static bool VerifyBytes(ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> publicKey)
    {
        if (publicKey.Length != PublicKeyByteLength || signature.Length != SignatureByteLength)
        {
            return false;
        }

        try
        {
            byte[] pubArray = publicKey.ToArray();
            byte[] sigArray = signature.ToArray();
            byte[] msgArray = message.ToArray();

            var publicParams = new Ed25519PublicKeyParameters(pubArray, 0);
            var verifier = new Ed25519Signer();
            verifier.Init(forSigning: false, publicParams);
            verifier.BlockUpdate(msgArray, 0, msgArray.Length);
            return verifier.VerifySignature(sigArray);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Verifies a Base64 64-byte Ed25519 signature over exact <paramref name="message"/> bytes against a Base64 32-byte public key.
    /// </summary>
    public static bool VerifyBytesBase64(ReadOnlySpan<byte> message, string? signatureBase64, string? expectedPublicKeyBase64)
    {
        if (!TryDecodeStrictBase64(signatureBase64, SignatureByteLength, out byte[]? rawSig) ||
            !TryDecodeStrictBase64(expectedPublicKeyBase64, PublicKeyByteLength, out byte[]? rawPub))
        {
            return false;
        }

        return VerifyBytes(message, rawSig, rawPub);
    }

    /// <summary>
    /// Verifies <paramref name="signature"/> over the exact UTF-8 bytes of <paramref name="exactUtf8Text"/>
    /// against a single pinned Base64 publisher public key, or throws <see cref="SignatureVerificationException"/>.
    /// </summary>
    public static void VerifyUtf8(string exactUtf8Text, SignatureBlock? signature, string pinnedPublicKeyBase64)
    {
        if (string.IsNullOrWhiteSpace(pinnedPublicKeyBase64))
        {
            throw new SignatureVerificationException("Pinned publisher public key is not configured.");
        }

        VerifyUtf8AgainstTrustedKeys(exactUtf8Text, signature, [pinnedPublicKeyBase64]);
    }

    /// <summary>
    /// Verifies <paramref name="signature"/> over the exact UTF-8 bytes of <paramref name="exactUtf8Text"/>
    /// against one or more trusted Base64 publisher public keys, or throws <see cref="SignatureVerificationException"/>.
    /// </summary>
    public static void VerifyUtf8AgainstTrustedKeys(
        string exactUtf8Text,
        SignatureBlock? signature,
        IEnumerable<string> trustedPublicKeys)
    {
        if (exactUtf8Text is null)
        {
            throw new SignatureVerificationException("Signed manifest UTF-8 payload is null.");
        }

        if (signature is null)
        {
            throw new SignatureVerificationException("Signature block is missing.");
        }

        if (trustedPublicKeys is null)
        {
            throw new SignatureVerificationException("Trusted public key collection is null.");
        }

        if (!string.Equals(signature.Alg, BlrConstants.SigningAlgorithm, StringComparison.Ordinal))
        {
            throw new SignatureVerificationException(
                $"Unsupported signature algorithm '{signature.Alg}'. Expected '{BlrConstants.SigningAlgorithm}'.");
        }

        byte[] signerPublicKey = DecodeStrictBase64(signature.PublicKey, PublicKeyByteLength, "Signature public_key");
        byte[] rawSignature = DecodeStrictBase64(signature.Signature, SignatureByteLength, "Ed25519 signature");
        string computedFingerprint = ComputeFingerprint(signerPublicKey);

        if (!string.IsNullOrEmpty(signature.KeyFingerprint) &&
            !string.Equals(signature.KeyFingerprint, computedFingerprint, StringComparison.Ordinal))
        {
            throw new SignatureVerificationException(
                $"Signature key_fingerprint '{signature.KeyFingerprint}' does not match public_key fingerprint '{computedFingerprint}'.");
        }

        bool anyTrustedConfigured = false;
        bool isTrustedSigner = false;
        foreach (string candidateBase64 in trustedPublicKeys)
        {
            if (string.IsNullOrWhiteSpace(candidateBase64))
            {
                continue;
            }

            byte[] trustedRaw = DecodeStrictBase64(candidateBase64.Trim(), PublicKeyByteLength, "Trusted publisher public key");
            anyTrustedConfigured = true;
            if (CryptographicOperations.FixedTimeEquals(signerPublicKey, trustedRaw))
            {
                isTrustedSigner = true;
            }
        }

        if (!anyTrustedConfigured)
        {
            throw new SignatureVerificationException("No trusted publisher public keys are registered.");
        }

        if (!isTrustedSigner)
        {
            throw new SignatureVerificationException(
                $"Manifest is signed by untrusted publisher key ({computedFingerprint}).");
        }

        byte[] utf8Bytes = Encoding.UTF8.GetBytes(exactUtf8Text);
        if (!VerifyBytes(utf8Bytes, rawSignature, signerPublicKey))
        {
            throw new SignatureVerificationException(
                "Ed25519 signature verification failed over signed_manifest UTF-8 bytes.");
        }
    }

    /// <summary>
    /// Non-throwing wrapper around <see cref="VerifyUtf8AgainstTrustedKeys"/>.
    /// </summary>
    public static bool TryVerifyUtf8(
        string exactUtf8Text,
        SignatureBlock? signature,
        IEnumerable<string> trustedPublicKeys,
        [NotNullWhen(false)] out string? error)
    {
        try
        {
            VerifyUtf8AgainstTrustedKeys(exactUtf8Text, signature, trustedPublicKeys);
            error = null;
            return true;
        }
        catch (SignatureVerificationException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static byte[] DecodeStrictBase64(string? base64, int expectedByteLength, string fieldLabel)
    {
        if (string.IsNullOrEmpty(base64))
        {
            throw new SignatureVerificationException($"{fieldLabel} must not be empty.");
        }

        if (base64.AsSpan().ContainsAny(WhitespaceChars))
        {
            throw new SignatureVerificationException($"{fieldLabel} must be strict Base64 without whitespace.");
        }

        byte[] buffer = new byte[expectedByteLength + 4];
        if (!Convert.TryFromBase64String(base64, buffer, out int bytesWritten))
        {
            throw new SignatureVerificationException($"{fieldLabel} is not valid Base64.");
        }

        if (bytesWritten != expectedByteLength)
        {
            throw new SignatureVerificationException(
                $"{fieldLabel} decoded to {bytesWritten} bytes; expected {expectedByteLength} bytes.");
        }

        byte[] exact = buffer[..bytesWritten];
        string canonicalBase64 = Convert.ToBase64String(exact);
        if (!string.Equals(base64, canonicalBase64, StringComparison.Ordinal))
        {
            throw new SignatureVerificationException($"{fieldLabel} is not in canonical Base64 form.");
        }

        return exact;
    }

    private static bool TryDecodeStrictBase64(
        string? base64,
        int expectedByteLength,
        [NotNullWhen(true)] out byte[]? decoded)
    {
        try
        {
            decoded = DecodeStrictBase64(base64, expectedByteLength, "Base64 field");
            return true;
        }
        catch (SignatureVerificationException)
        {
            decoded = null;
            return false;
        }
    }
}
