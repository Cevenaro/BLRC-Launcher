using System.Text.Json.Serialization;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Server.Storage;

/// <summary>
/// Persisted server state stored atomically at <c>&lt;DataDir&gt;/state.json</c>.
/// </summary>
public sealed class PersistedServerState
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("setup_code_sha256")]
    public string? SetupCodeSha256 { get; set; }

    [JsonPropertyName("owner")]
    public OwnerAccountRecord? Owner { get; set; }

    [JsonPropertyName("sessions")]
    public List<SessionRecord> Sessions { get; set; } = [];

    [JsonPropertyName("tokens")]
    public List<ApiTokenRecord> Tokens { get; set; } = [];

    [JsonPropertyName("publishers")]
    public List<PublisherKeyRecord> Publishers { get; set; } = [];

    [JsonPropertyName("active_version")]
    public string? ActiveVersion { get; set; }

    [JsonPropertyName("releases")]
    public List<PublishedReleaseRecord> Releases { get; set; } = [];

    [JsonPropertyName("next_audit_id")]
    public long NextAuditId { get; set; } = 1;

    [JsonPropertyName("audit")]
    public List<AuditEntryDto> Audit { get; set; } = [];
}

public sealed record OwnerAccountRecord(
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("password_salt")] string PasswordSalt,
    [property: JsonPropertyName("password_hash")] string PasswordHash,
    [property: JsonPropertyName("iterations")] int Iterations,
    [property: JsonPropertyName("created_at")] string CreatedAt);

public sealed record SessionRecord(
    [property: JsonPropertyName("session_sha256")] string SessionSha256,
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("created_at")] string CreatedAt,
    [property: JsonPropertyName("expires_at")] string ExpiresAt);

public sealed class ApiTokenRecord
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("token_prefix")]
    public required string TokenPrefix { get; init; }

    [JsonPropertyName("token_sha256")]
    public required string TokenSha256 { get; init; }

    [JsonPropertyName("scopes")]
    public required List<string> Scopes { get; init; }

    [JsonPropertyName("created_at")]
    public required string CreatedAt { get; init; }

    [JsonPropertyName("created_by")]
    public required string CreatedBy { get; init; }

    [JsonPropertyName("expires_at")]
    public string? ExpiresAt { get; init; }

    [JsonPropertyName("last_used_at")]
    public string? LastUsedAt { get; set; }

    [JsonPropertyName("revoked_at")]
    public string? RevokedAt { get; set; }

    public TokenSummaryDto ToSummary() => new(
        Id,
        Name,
        TokenPrefix,
        Scopes.ToArray(),
        CreatedAt,
        CreatedBy,
        ExpiresAt,
        LastUsedAt,
        RevokedAt);
}

public sealed class PublisherKeyRecord
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("public_key")]
    public required string PublicKey { get; init; }

    [JsonPropertyName("fingerprint")]
    public required string Fingerprint { get; init; }

    [JsonPropertyName("created_at")]
    public required string CreatedAt { get; init; }

    [JsonPropertyName("created_by")]
    public required string CreatedBy { get; init; }

    [JsonPropertyName("revoked_at")]
    public string? RevokedAt { get; set; }

    public PublisherDto ToDto() => new(
        Id,
        Name,
        PublicKey,
        Fingerprint,
        CreatedAt,
        CreatedBy,
        RevokedAt);
}

public sealed record PublishedReleaseRecord(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("notes")] string Notes,
    [property: JsonPropertyName("built_at")] string BuiltAt,
    [property: JsonPropertyName("published_at")] string PublishedAt,
    [property: JsonPropertyName("published_by")] string PublishedBy,
    [property: JsonPropertyName("key_fingerprint")] string KeyFingerprint,
    [property: JsonPropertyName("file_count")] int FileCount,
    [property: JsonPropertyName("total_bytes")] long TotalBytes)
{
    public ReleaseSummaryDto ToSummary(string? activeVersion) => new(
        Version,
        Notes,
        BuiltAt,
        PublishedAt,
        PublishedBy,
        KeyFingerprint,
        FileCount,
        TotalBytes,
        string.Equals(Version, activeVersion, StringComparison.Ordinal));
}

/// <summary>
/// Request payload for <c>POST /api/admin/releases/preview</c> so the browser Web UI obtains
/// byte-identical canonical <c>signed_manifest</c> JSON from <see cref="ManifestSerializer"/>.
/// </summary>
public sealed record PreviewReleaseRequest(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("notes")] string? Notes,
    [property: JsonPropertyName("files")] IReadOnlyList<ManifestFileEntry> Files);

/// <summary>
/// Canonical manifest preview returned by <c>POST /api/admin/releases/preview</c>.
/// </summary>
public sealed record PreviewReleaseResponse(
    [property: JsonPropertyName("signed_manifest")] string SignedManifest);

/// <summary>
/// Authenticated admin/publisher caller context resolved from either <c>blr_cu_session</c> cookie or <c>Authorization: Bearer</c> token.
/// </summary>
public sealed record AuthenticatedActor(
    string DisplayName,
    bool IsOwnerSession,
    IReadOnlySet<string> Scopes)
{
    public bool IsAdminOrOwner => IsOwnerSession || Scopes.Contains("admin");
    public bool CanPublish => IsAdminOrOwner || Scopes.Contains("publish");
    public bool CanRead => CanPublish || Scopes.Contains("read");
}
