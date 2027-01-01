using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// Single allowlisted client file entry in a release manifest.
/// </summary>
public sealed record ManifestFileEntry(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("install_mode")] string InstallMode = BlrConstants.InstallModeEnforce);

/// <summary>
/// Pinned identity of untouched stock v1.40 <c>BLR.exe</c> (verified locally; never hosted or downloaded).
/// </summary>
public sealed record StockExePin(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256)
{
    public static StockExePin Default => BlrConstants.DefaultStockExePin;
}

/// <summary>
/// Detached Ed25519 signature metadata covering the exact UTF-8 bytes of <c>signed_manifest</c>.
/// </summary>
public sealed record SignatureBlock(
    [property: JsonPropertyName("alg")] string Alg,
    [property: JsonPropertyName("public_key")] string PublicKey,
    [property: JsonPropertyName("signature")] string Signature,
    [property: JsonPropertyName("key_fingerprint")] string KeyFingerprint);

/// <summary>
/// Inner canonical client release manifest serialized into <see cref="SignedReleaseEnvelope.SignedManifest"/>
/// and covered by Ed25519 signature.
/// </summary>
public sealed record ClientReleaseManifest(
    [property: JsonPropertyName("format")] int Format,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("notes")] string Notes,
    [property: JsonPropertyName("built_at")] string BuiltAt,
    [property: JsonPropertyName("stock_exe")] StockExePin StockExe,
    [property: JsonPropertyName("files")] IReadOnlyList<ManifestFileEntry> Files);

/// <summary>
/// Outer wire envelope served by <c>GET /v1/manifest</c> and stored per release on the update server.
/// </summary>
public sealed record SignedReleaseEnvelope(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("notes")] string Notes,
    [property: JsonPropertyName("published_at")] string PublishedAt,
    [property: JsonPropertyName("stock_exe")] StockExePin StockExe,
    [property: JsonPropertyName("files")] IReadOnlyList<ManifestFileEntry> Files,
    [property: JsonPropertyName("signed_manifest")] string SignedManifest,
    [property: JsonPropertyName("signature")] SignatureBlock Signature);

/// <summary>
/// Builds canonical <see cref="ClientReleaseManifest"/> documents and signs/serializes <see cref="SignedReleaseEnvelope"/> instances.
/// </summary>
public static class ManifestSerializer
{
    /// <summary>Formats a <see cref="DateTimeOffset"/> as UTC ISO-8601 (<c>yyyy-MM-ddTHH:mm:ssZ</c>).</summary>
    public static string FormatTimestampUtc(DateTimeOffset timestamp)
        => timestamp.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    /// <summary>
    /// Constructs a canonical <see cref="ClientReleaseManifest"/> with <c>files</c> sorted ordinally by <c>path</c>
    /// and validates all invariants.
    /// </summary>
    public static ClientReleaseManifest CreateManifest(
        string version,
        IEnumerable<ManifestFileEntry> files,
        string? notes = null,
        DateTimeOffset? builtAt = null,
        StockExePin? stockExe = null)
    {
        ArgumentNullException.ThrowIfNull(files);

        var sortedFiles = files
            .OrderBy(static f => f.Path, StringComparer.Ordinal)
            .Select(static f => f with { Sha256 = f.Sha256?.ToLowerInvariant() ?? string.Empty })
            .ToArray();

        var manifest = new ClientReleaseManifest(
            Format: BlrConstants.CurrentManifestFormat,
            Version: version,
            Notes: notes ?? string.Empty,
            BuiltAt: FormatTimestampUtc(builtAt ?? DateTimeOffset.UtcNow),
            StockExe: stockExe ?? BlrConstants.DefaultStockExePin,
            Files: sortedFiles);

        ManifestVerifier.ValidateManifest(manifest);
        return manifest;
    }

    /// <summary>
    /// Validates <paramref name="manifest"/> and serializes it into compact canonical JSON suitable for Ed25519 signing.
    /// </summary>
    public static string SerializeCanonicalManifest(ClientReleaseManifest manifest)
    {
        ManifestVerifier.ValidateManifest(manifest);
        return JsonSerializer.Serialize(manifest, ProtocolJson.CanonicalManifestOptions);
    }

    /// <summary>
    /// Serializes <paramref name="manifest"/>, signs its exact UTF-8 bytes with <paramref name="publisherKey"/>,
    /// and returns a verified <see cref="SignedReleaseEnvelope"/>.
    /// </summary>
    public static SignedReleaseEnvelope CreateSignedEnvelope(
        ClientReleaseManifest manifest,
        PublisherKeyFile publisherKey,
        DateTimeOffset? publishedAt = null)
    {
        string signedManifestJson = SerializeCanonicalManifest(manifest);
        SignatureBlock signature = Ed25519Signing.SignUtf8(signedManifestJson, publisherKey);

        var envelope = new SignedReleaseEnvelope(
            Version: manifest.Version,
            Notes: manifest.Notes,
            PublishedAt: FormatTimestampUtc(publishedAt ?? DateTimeOffset.UtcNow),
            StockExe: manifest.StockExe,
            Files: manifest.Files,
            SignedManifest: signedManifestJson,
            Signature: signature);

        ManifestVerifier.VerifyAndParse(envelope, [publisherKey.PublicKey]);
        return envelope;
    }

    /// <summary>
    /// Serializes <paramref name="manifest"/>, signs its exact UTF-8 bytes with <paramref name="privateKeyBase64"/>,
    /// and returns a verified <see cref="SignedReleaseEnvelope"/>.
    /// </summary>
    public static SignedReleaseEnvelope CreateSignedEnvelope(
        ClientReleaseManifest manifest,
        string privateKeyBase64,
        DateTimeOffset? publishedAt = null)
    {
        PublisherKeyFile derived = Ed25519Signing.FromPrivateKeyBase64(privateKeyBase64);
        return CreateSignedEnvelope(manifest, derived, publishedAt);
    }

    /// <summary>
    /// Convenience factory that builds a sorted <see cref="ClientReleaseManifest"/> and signs it into a <see cref="SignedReleaseEnvelope"/>.
    /// </summary>
    public static SignedReleaseEnvelope CreateSignedEnvelope(
        string version,
        IEnumerable<ManifestFileEntry> files,
        PublisherKeyFile publisherKey,
        string? notes = null,
        DateTimeOffset? builtAt = null,
        DateTimeOffset? publishedAt = null)
    {
        ClientReleaseManifest manifest = CreateManifest(version, files, notes, builtAt);
        return CreateSignedEnvelope(manifest, publisherKey, publishedAt ?? builtAt);
    }

    /// <summary>
    /// Verifies a pre-signed <paramref name="signedManifest"/> + <paramref name="signature"/> against
    /// <paramref name="trustedPublicKeys"/>, parses the inner manifest, and constructs a canonical <see cref="SignedReleaseEnvelope"/>.
    /// </summary>
    public static SignedReleaseEnvelope CreateEnvelopeFromPreSigned(
        string signedManifest,
        SignatureBlock signature,
        IEnumerable<string> trustedPublicKeys,
        DateTimeOffset? publishedAt = null)
    {
        Ed25519Signing.VerifyUtf8AgainstTrustedKeys(signedManifest, signature, trustedPublicKeys);

        ClientReleaseManifest inner = ManifestVerifier.ParseAndValidateManifestJson(signedManifest);
        string computedFingerprint = Ed25519Signing.ComputeFingerprintFromBase64(signature.PublicKey);
        SignatureBlock normalizedSignature = string.IsNullOrEmpty(signature.KeyFingerprint)
            ? signature with { KeyFingerprint = computedFingerprint }
            : signature;

        var envelope = new SignedReleaseEnvelope(
            Version: inner.Version,
            Notes: inner.Notes,
            PublishedAt: FormatTimestampUtc(publishedAt ?? DateTimeOffset.UtcNow),
            StockExe: inner.StockExe,
            Files: inner.Files,
            SignedManifest: signedManifest,
            Signature: normalizedSignature);

        ManifestVerifier.VerifyAndParse(envelope, trustedPublicKeys);
        return envelope;
    }

    /// <summary>Serializes a <see cref="SignedReleaseEnvelope"/> using <see cref="ProtocolJson"/>.</summary>
    public static string SerializeEnvelope(SignedReleaseEnvelope envelope, bool indented = false)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return JsonSerializer.Serialize(
            envelope,
            indented ? ProtocolJson.IndentedOptions : ProtocolJson.Options);
    }

    /// <summary>Deserializes a <see cref="SignedReleaseEnvelope"/> from JSON without verifying its signature.</summary>
    public static SignedReleaseEnvelope DeserializeEnvelope(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ManifestVerificationException("Release envelope JSON must not be empty.");
        }

        try
        {
            return JsonSerializer.Deserialize<SignedReleaseEnvelope>(json, ProtocolJson.Options)
                   ?? throw new ManifestVerificationException("Release envelope JSON deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new ManifestVerificationException($"Malformed release envelope JSON: {ex.Message}", ex);
        }
    }
}

/// <summary>
/// Verifies cryptographic authenticity, outer/inner consistency, stock <c>BLR.exe</c> pin invariants,
/// and client file allowlist rules on <see cref="SignedReleaseEnvelope"/> and <see cref="ClientReleaseManifest"/>.
/// </summary>
public static class ManifestVerifier
{
    /// <summary>
    /// Verifies the Ed25519 signature over the exact UTF-8 bytes of <paramref name="envelope"/>'s <c>signed_manifest</c>
    /// against <paramref name="trustedPublicKeys"/>, validates the inner manifest (version, stock pin, allowlisted sorted files),
    /// and ensures every outer envelope field matches the signed inner manifest.
    /// </summary>
    public static ClientReleaseManifest VerifyAndParse(
        SignedReleaseEnvelope? envelope,
        IEnumerable<string> trustedPublicKeys)
    {
        if (envelope is null)
        {
            throw new ManifestVerificationException("Signed release envelope is null.");
        }

        if (string.IsNullOrEmpty(envelope.SignedManifest))
        {
            throw new ManifestVerificationException("Signed release envelope is missing signed_manifest.");
        }

        if (string.IsNullOrWhiteSpace(envelope.PublishedAt))
        {
            throw new ManifestVerificationException("Signed release envelope is missing published_at.");
        }

        // 1. Cryptographically authenticate exact UTF-8 bytes of signed_manifest BEFORE trusting inner JSON.
        Ed25519Signing.VerifyUtf8AgainstTrustedKeys(envelope.SignedManifest, envelope.Signature, trustedPublicKeys);

        // 2. Parse and validate inner ClientReleaseManifest.
        ClientReleaseManifest inner = ParseAndValidateManifestJson(envelope.SignedManifest);

        // 3. Verify outer convenience fields match signed inner manifest 1:1.
        if (!string.Equals(envelope.Version, inner.Version, StringComparison.Ordinal))
        {
            throw new ManifestVerificationException(
                $"Envelope version '{envelope.Version}' does not match signed_manifest version '{inner.Version}'.");
        }

        if (!string.Equals(envelope.Notes, inner.Notes, StringComparison.Ordinal))
        {
            throw new ManifestVerificationException(
                "Envelope notes field does not match signed_manifest notes.");
        }

        if (envelope.StockExe != inner.StockExe)
        {
            throw new ManifestVerificationException(
                "Envelope stock_exe field does not match signed_manifest stock_exe.");
        }

        if (envelope.Files is null || envelope.Files.Count != inner.Files.Count)
        {
            throw new ManifestVerificationException(
                "Envelope files count does not match signed_manifest files count.");
        }

        for (int i = 0; i < inner.Files.Count; i++)
        {
            if (envelope.Files[i] != inner.Files[i])
            {
                throw new ManifestVerificationException(
                    $"Envelope file entry at index {i} ('{envelope.Files[i]?.Path}') does not match signed_manifest ('{inner.Files[i].Path}').");
            }
        }

        return inner;
    }

    /// <summary>
    /// Verifies <paramref name="envelope"/> against a single pinned Base64 publisher public key.
    /// </summary>
    public static ClientReleaseManifest VerifyAndParse(SignedReleaseEnvelope? envelope, string pinnedPublicKey)
    {
        if (string.IsNullOrWhiteSpace(pinnedPublicKey))
        {
            throw new SignatureVerificationException("Pinned publisher public key must not be empty.");
        }

        return VerifyAndParse(envelope, [pinnedPublicKey]);
    }

    /// <summary>
    /// Deserializes <paramref name="envelopeJson"/> and verifies it against <paramref name="trustedPublicKeys"/>.
    /// </summary>
    public static (SignedReleaseEnvelope Envelope, ClientReleaseManifest Manifest) VerifyAndParseJson(
        string envelopeJson,
        IEnumerable<string> trustedPublicKeys)
    {
        SignedReleaseEnvelope envelope = ManifestSerializer.DeserializeEnvelope(envelopeJson);
        ClientReleaseManifest manifest = VerifyAndParse(envelope, trustedPublicKeys);
        return (envelope, manifest);
    }

    /// <summary>
    /// Deserializes <paramref name="envelopeJson"/> and verifies it against a single <paramref name="pinnedPublicKey"/>.
    /// </summary>
    public static (SignedReleaseEnvelope Envelope, ClientReleaseManifest Manifest) VerifyAndParseJson(
        string envelopeJson,
        string pinnedPublicKey)
    {
        if (string.IsNullOrWhiteSpace(pinnedPublicKey))
        {
            throw new SignatureVerificationException("Pinned publisher public key must not be empty.");
        }

        return VerifyAndParseJson(envelopeJson, [pinnedPublicKey]);
    }

    /// <summary>
    /// Parses <paramref name="manifestJson"/> and validates all <see cref="ClientReleaseManifest"/> invariants.
    /// </summary>
    public static ClientReleaseManifest ParseAndValidateManifestJson(string manifestJson)
    {
        if (string.IsNullOrWhiteSpace(manifestJson))
        {
            throw new ManifestVerificationException("signed_manifest JSON must not be empty.");
        }

        ClientReleaseManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ClientReleaseManifest>(manifestJson, ProtocolJson.Options);
        }
        catch (JsonException ex)
        {
            throw new ManifestVerificationException($"Malformed signed_manifest JSON: {ex.Message}", ex);
        }

        ValidateManifest(manifest);
        return manifest!;
    }

    /// <summary>
    /// Validates format, version, timestamp, stock <c>BLR.exe</c> pin, allowlisted paths, hashes, install modes, and ordinal sorting.
    /// </summary>
    public static void ValidateManifest(ClientReleaseManifest? manifest)
    {
        if (manifest is null)
        {
            throw new ManifestVerificationException("Client release manifest is null.");
        }

        if (manifest.Format != BlrConstants.CurrentManifestFormat)
        {
            throw new ManifestVerificationException(
                $"Unsupported manifest format {manifest.Format}. Expected {BlrConstants.CurrentManifestFormat}.");
        }

        if (!ReleaseVersion.IsValid(manifest.Version))
        {
            throw new ManifestVerificationException(
                $"Invalid release version '{manifest.Version}'. Expected 'v140-build-vMAJOR.MINOR.PATCH' without leading zeros, with a trailing 'b' for the beta track.");
        }

        if (manifest.Notes is null)
        {
            throw new ManifestVerificationException("Manifest notes must not be null.");
        }

        if (string.IsNullOrWhiteSpace(manifest.BuiltAt))
        {
            throw new ManifestVerificationException("Manifest built_at must not be empty.");
        }

        ValidateStockExePin(manifest.StockExe);
        ValidateFileEntries(manifest.Files);
    }

    /// <summary>
    /// Ensures <paramref name="stockExe"/> exactly matches the untouched v1.40 <c>BLR.exe</c> pin.
    /// </summary>
    public static void ValidateStockExePin(StockExePin? stockExe)
    {
        if (stockExe is null)
        {
            throw new ManifestVerificationException("Manifest stock_exe pin is missing.");
        }

        if (!string.Equals(stockExe.Path, BlrConstants.StockExeRelativePath, StringComparison.Ordinal) ||
            stockExe.Size != BlrConstants.StockExeSize ||
            !string.Equals(stockExe.Sha256, BlrConstants.StockExeSha256, StringComparison.Ordinal))
        {
            throw new ManifestVerificationException(
                $"Manifest stock_exe pin does not match stock v1.40 BLR.exe ({BlrConstants.StockExeRelativePath}, {BlrConstants.StockExeSize} bytes, {BlrConstants.StockExeSha256}).");
        }
    }

    /// <summary>
    /// Validates every entry in <paramref name="files"/> against <see cref="AllowlistRules"/>, SHA-256 format,
    /// install mode rules, strict ordinal path ordering, and Windows case-insensitive uniqueness.
    /// </summary>
    public static void ValidateFileEntries(IReadOnlyList<ManifestFileEntry>? files)
    {
        if (files is null)
        {
            throw new ManifestVerificationException("Manifest files list is null.");
        }

        var caseInsensitivePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? previousOrdinalPath = null;

        for (int i = 0; i < files.Count; i++)
        {
            ManifestFileEntry? entry = files[i];
            if (entry is null)
            {
                throw new ManifestVerificationException($"Manifest file entry at index {i} is null.");
            }

            AllowlistRules.EnsureAllowedManifestPath(entry.Path);

            if (previousOrdinalPath is not null)
            {
                int cmp = StringComparer.Ordinal.Compare(previousOrdinalPath, entry.Path);
                if (cmp == 0)
                {
                    throw new ManifestVerificationException($"Duplicate manifest file path '{entry.Path}'.");
                }

                if (cmp > 0)
                {
                    throw new ManifestVerificationException(
                        $"Manifest files must be sorted ordinally by path ('{entry.Path}' appeared after '{previousOrdinalPath}').");
                }
            }

            if (!caseInsensitivePaths.Add(entry.Path))
            {
                throw new AllowlistViolationException(
                    $"Manifest contains case-colliding path '{entry.Path}', which is unsafe on Windows Live directories.");
            }

            if (entry.Size < 0)
            {
                throw new ManifestVerificationException(
                    $"Manifest file '{entry.Path}' has negative size {entry.Size}.");
            }

            if (!Sha256Helper.IsValidHexSha256(entry.Sha256, allowUppercase: false))
            {
                throw new ManifestVerificationException(
                    $"Manifest file '{entry.Path}' has invalid lowercase SHA-256 '{entry.Sha256}'.");
            }

            if (!AllowlistRules.IsValidInstallMode(entry.InstallMode))
            {
                throw new ManifestVerificationException(
                    $"Manifest file '{entry.Path}' has unsupported install_mode '{entry.InstallMode}'. Expected 'enforce' or 'if_missing'.");
            }

            previousOrdinalPath = entry.Path;
        }
    }
}
