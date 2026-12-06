using System.Text.Json.Serialization;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// Health response returned by the public player listener (<c>GET /v1/health</c>).
/// </summary>
public sealed record PublicHealthResponse(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("active_version")] string? ActiveVersion = null);

/// <summary>
/// Standard JSON error payload returned by Admin and Public API endpoints.
/// </summary>
public sealed record ApiErrorResponse(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("code")] string? Code = null);

/// <summary>
/// Queries the update server for which SHA-256 blobs are not yet present in content-addressed storage.
/// </summary>
public sealed record MissingBlobsRequest(
    [property: JsonPropertyName("hashes")] IReadOnlyList<string> Hashes);

/// <summary>
/// Lists SHA-256 digests that must be uploaded before publishing a release.
/// </summary>
public sealed record MissingBlobsResponse(
    [property: JsonPropertyName("missing")] IReadOnlyList<string> Missing,
    [property: JsonPropertyName("present_count")] int PresentCount = 0);

/// <summary>
/// Result of uploading a content-addressed file blob to <c>/api/admin/blobs/{sha256}</c>.
/// </summary>
public sealed record BlobUploadResult(
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("already_existed")] bool AlreadyExisted);

/// <summary>
/// Publishes an Ed25519-signed client release manifest (and optionally promotes it to the active live release).
/// </summary>
public sealed record PublishReleaseRequest(
    [property: JsonPropertyName("signed_manifest")] string SignedManifest,
    [property: JsonPropertyName("signature")] SignatureBlock Signature,
    [property: JsonPropertyName("activate")] bool Activate = true)
{
    /// <summary>Creates a <see cref="PublishReleaseRequest"/> from a locally signed <see cref="SignedReleaseEnvelope"/>.</summary>
    public static PublishReleaseRequest FromEnvelope(SignedReleaseEnvelope envelope, bool activate = true)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return new PublishReleaseRequest(envelope.SignedManifest, envelope.Signature, activate);
    }
}

/// <summary>
/// Compact release summary row returned in overview and release listing responses.
/// </summary>
public sealed record ReleaseSummaryDto(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("notes")] string Notes,
    [property: JsonPropertyName("built_at")] string BuiltAt,
    [property: JsonPropertyName("published_at")] string PublishedAt,
    [property: JsonPropertyName("published_by")] string PublishedBy,
    [property: JsonPropertyName("key_fingerprint")] string KeyFingerprint,
    [property: JsonPropertyName("file_count")] int FileCount,
    [property: JsonPropertyName("total_bytes")] long TotalBytes,
    [property: JsonPropertyName("is_active")] bool IsActive);

/// <summary>
/// Full release detail including the stored <see cref="SignedReleaseEnvelope"/>.
/// </summary>
public sealed record ReleaseDetailDto(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("notes")] string Notes,
    [property: JsonPropertyName("built_at")] string BuiltAt,
    [property: JsonPropertyName("published_at")] string PublishedAt,
    [property: JsonPropertyName("published_by")] string PublishedBy,
    [property: JsonPropertyName("is_active")] bool IsActive,
    [property: JsonPropertyName("total_bytes")] long TotalBytes,
    [property: JsonPropertyName("envelope")] SignedReleaseEnvelope Envelope);

/// <summary>
/// Switches or rolls back the active live client release served on <c>GET /v1/manifest</c>.
/// </summary>
public sealed record SetActiveReleaseRequest(
    [property: JsonPropertyName("version")] string Version);

/// <summary>
/// Reports whether initial owner setup is required and whether the caller holds a valid admin session/token.
/// </summary>
public sealed record AuthStatusResponse(
    [property: JsonPropertyName("setup_required")] bool SetupRequired,
    [property: JsonPropertyName("authenticated")] bool Authenticated,
    [property: JsonPropertyName("username")] string? Username = null);

/// <summary>
/// Completes one-time bootstrap of the owner account using the setup code printed to container logs.
/// </summary>
public sealed record SetupOwnerRequest(
    [property: JsonPropertyName("setup_code")] string SetupCode,
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("password")] string Password);

/// <summary>
/// Authenticates an admin operator session on the Admin UI.
/// </summary>
public sealed record LoginRequest(
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("password")] string Password);

/// <summary>
/// Requests a new bearer API token for CLI publishing or automation.
/// </summary>
public sealed record CreateTokenRequest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("scopes")] IReadOnlyList<string>? Scopes = null,
    [property: JsonPropertyName("expires_in_days")] int? ExpiresInDays = null);

/// <summary>
/// Metadata summary of a bearer API token (never includes the raw token secret).
/// </summary>
public sealed record TokenSummaryDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("token_prefix")] string TokenPrefix,
    [property: JsonPropertyName("scopes")] IReadOnlyList<string> Scopes,
    [property: JsonPropertyName("created_at")] string CreatedAt,
    [property: JsonPropertyName("created_by")] string CreatedBy,
    [property: JsonPropertyName("expires_at")] string? ExpiresAt = null,
    [property: JsonPropertyName("last_used_at")] string? LastUsedAt = null,
    [property: JsonPropertyName("revoked_at")] string? RevokedAt = null);

/// <summary>
/// Returned once upon token creation containing the raw bearer secret alongside its <see cref="TokenSummaryDto"/>.
/// </summary>
public sealed record CreateTokenResponse(
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("summary")] TokenSummaryDto Summary);

/// <summary>
/// Registers a trusted Ed25519 publisher public key on the server.
/// </summary>
public sealed record RegisterPublisherRequest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("public_key")] string PublicKey);

/// <summary>
/// Represents a trusted Ed25519 publisher key registered on the server.
/// </summary>
public sealed record PublisherDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("public_key")] string PublicKey,
    [property: JsonPropertyName("fingerprint")] string Fingerprint,
    [property: JsonPropertyName("created_at")] string CreatedAt,
    [property: JsonPropertyName("created_by")] string CreatedBy,
    [property: JsonPropertyName("revoked_at")] string? RevokedAt = null);

/// <summary>
/// Immutable chronological audit log record for administrative and publishing actions.
/// </summary>
public sealed record AuditEntryDto(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("timestamp")] string Timestamp,
    [property: JsonPropertyName("actor")] string Actor,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("target")] string? Target = null,
    [property: JsonPropertyName("detail")] string? Detail = null,
    [property: JsonPropertyName("ip_address")] string? IpAddress = null);

/// <summary>
/// Dashboard overview returned by <c>GET /api/admin/overview</c>.
/// </summary>
public sealed record ServerOverviewResponse(
    [property: JsonPropertyName("server_version")] string ServerVersion,
    [property: JsonPropertyName("active_version")] string? ActiveVersion,
    [property: JsonPropertyName("release_count")] int ReleaseCount,
    [property: JsonPropertyName("blob_count")] int BlobCount,
    [property: JsonPropertyName("blob_storage_bytes")] long BlobStorageBytes,
    [property: JsonPropertyName("publisher_count")] int PublisherCount,
    [property: JsonPropertyName("active_token_count")] int ActiveTokenCount,
    [property: JsonPropertyName("releases")] IReadOnlyList<ReleaseSummaryDto> Releases);
