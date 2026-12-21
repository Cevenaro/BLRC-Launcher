using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlrClientUpdate.Protocol;
using BlrClientUpdate.Server.Configuration;
using BlrClientUpdate.Server.Security;

namespace BlrClientUpdate.Server.Storage;

/// <summary>
/// Structured HTTP API exception carrying status code and machine-readable error code.
/// </summary>
public sealed class ServerApiException : Exception
{
    public ServerApiException(int statusCode, string message, string? errorCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    public int StatusCode { get; }
    public string? ErrorCode { get; }
}

/// <summary>
/// Thread-safe persistent repository managing content-addressed SHA-256 blobs, Ed25519-signed releases,
/// owner sessions, API bearer tokens, publisher public keys, and bounded audit history under <c>DataDir</c>.
/// </summary>
public sealed class ServerStore
{
    private const int MaxStoredAuditEntries = 1000;
    private const int DefaultReturnedAuditEntries = 200;
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(14);
    private static readonly FrozenSet<string> ValidTokenScopes = new[] { "publish", "admin", "read" }.ToFrozenSet(StringComparer.Ordinal);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ServerOptions _options;
    private readonly ILogger<ServerStore> _logger;
    private readonly object _stateLock = new();

    private readonly string _blobsDir;
    private readonly string _releasesDir;
    private readonly string _tmpDir;
    private readonly string _stateFilePath;

    private PersistedServerState _state = new();
    private Dictionary<string, SignedReleaseEnvelope> _envelopesByVersion = new(StringComparer.Ordinal);
    private volatile FrozenSet<string> _referencedBlobHashes = FrozenSet<string>.Empty;
    private volatile string? _activeVersionSnapshot;

    public ServerStore(ServerOptions options, ILogger<ServerStore> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _blobsDir = Path.Combine(_options.DataDir, "blobs");
        _releasesDir = Path.Combine(_options.DataDir, "releases");
        _tmpDir = Path.Combine(_options.DataDir, "tmp");
        _stateFilePath = Path.Combine(_options.DataDir, "state.json");
    }

    public void Initialize()
    {
        Directory.CreateDirectory(_options.DataDir);
        Directory.CreateDirectory(_blobsDir);
        Directory.CreateDirectory(_releasesDir);
        Directory.CreateDirectory(_tmpDir);

        CleanupTempDirectory();

        lock (_stateLock)
        {
            if (File.Exists(_stateFilePath))
            {
                string rawState = File.ReadAllText(_stateFilePath, Encoding.UTF8);
                _state = JsonSerializer.Deserialize<PersistedServerState>(rawState, ProtocolJson.Options)
                         ?? new PersistedServerState();
            }
            else
            {
                _state = new PersistedServerState();
            }

            PruneExpiredSessionsLocked(DateTimeOffset.UtcNow);
            LoadPublishedEnvelopesLocked();

            if (_state.Owner is null)
            {
                string setupCode = !string.IsNullOrWhiteSpace(_options.BootstrapSetupCode)
                    ? _options.BootstrapSetupCode
                    : PasswordHasher.GenerateSetupCode();

                _state.SetupCodeSha256 = Sha256Helper.ComputeUtf8Hex(setupCode);
                SaveStateLocked();

                string bannerLine = $"BLR CLIENT UPDATE SERVER - FIRST-RUN SETUP CODE: {setupCode}";
                string separator = new('=', bannerLine.Length);
                Console.WriteLine(separator);
                Console.WriteLine(bannerLine);
                Console.WriteLine(separator);
                _logger.LogWarning("{Banner}", bannerLine);
            }
            else if (_state.SetupCodeSha256 is not null)
            {
                _state.SetupCodeSha256 = null;
                SaveStateLocked();
            }
        }
    }

    // -------------------------------------------------------------------------
    // Public read-only fast paths (used by Port 5120 Player API)
    // -------------------------------------------------------------------------

    public string? GetActiveVersion() => _activeVersionSnapshot;

    public SignedReleaseEnvelope? GetPublishedEnvelope(string? version = null)
    {
        lock (_stateLock)
        {
            string? targetVersion = string.IsNullOrWhiteSpace(version)
                ? _state.ActiveVersion
                : version.Trim();

            if (string.IsNullOrEmpty(targetVersion) || !ReleaseVersion.IsValid(targetVersion))
            {
                return null;
            }

            return _envelopesByVersion.GetValueOrDefault(targetVersion);
        }
    }

    public (FileStream Stream, long Length)? TryOpenPublishedBlob(string sha256)
    {
        if (!Sha256Helper.IsValidHexSha256(sha256, allowUppercase: false))
        {
            throw new ServerApiException(
                StatusCodes.Status400BadRequest,
                "Invalid SHA-256 digest. Expected 64 lowercase hexadecimal characters.",
                "invalid_sha256");
        }

        if (!_referencedBlobHashes.Contains(sha256))
        {
            return null;
        }

        string blobPath = GetBlobFilePath(sha256);
        var info = new FileInfo(blobPath);
        if (!info.Exists)
        {
            return null;
        }

        var stream = new FileStream(
            blobPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        return (stream, stream.Length);
    }

    // -------------------------------------------------------------------------
    // Authentication & Session Management
    // -------------------------------------------------------------------------

    public AuthStatusResponse GetAuthStatus(AuthenticatedActor? actor)
    {
        lock (_stateLock)
        {
            bool setupRequired = _state.Owner is null;
            return new AuthStatusResponse(
                SetupRequired: setupRequired,
                Authenticated: actor is not null,
                Username: actor?.DisplayName);
        }
    }

    public AuthenticatedActor? AuthenticateRequest(HttpContext context)
    {
        // 1. Check Authorization: Bearer <token>
        string? authHeader = context.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(authHeader) &&
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            string rawToken = authHeader["Bearer ".Length..].Trim();
            if (string.IsNullOrEmpty(rawToken))
            {
                return null;
            }

            return AuthenticateBearerToken(rawToken);
        }

        // 2. Check blr_cu_session HttpOnly cookie
        if (context.Request.Cookies.TryGetValue(ServerOptions.SessionCookieName, out string? rawCookie) &&
            !string.IsNullOrWhiteSpace(rawCookie))
        {
            return AuthenticateSessionCookie(rawCookie.Trim());
        }

        return null;
    }

    public (AuthStatusResponse Status, string SessionSecret) SetupOwner(SetupOwnerRequest request, string clientIp)
    {
        if (request is null)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Request body is required.", "bad_request");
        }

        string setupCode = request.SetupCode?.Trim() ?? string.Empty;
        string username = request.Username?.Trim() ?? string.Empty;
        string password = request.Password ?? string.Empty;

        if (string.IsNullOrEmpty(setupCode))
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Setup code is required.", "missing_setup_code");
        }

        if (username.Length is < 2 or > 64 || username.Any(char.IsControl))
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Username must be between 2 and 64 characters.", "invalid_username");
        }

        if (password.Length < PasswordHasher.MinimumPasswordLength)
        {
            throw new ServerApiException(
                StatusCodes.Status400BadRequest,
                $"Password must be at least {PasswordHasher.MinimumPasswordLength} characters.",
                "weak_password");
        }

        string providedCodeHash = Sha256Helper.ComputeUtf8Hex(setupCode);

        lock (_stateLock)
        {
            if (_state.Owner is not null)
            {
                throw new ServerApiException(StatusCodes.Status409Conflict, "Owner account has already been configured.", "already_setup");
            }

            if (string.IsNullOrEmpty(_state.SetupCodeSha256) ||
                !Sha256Helper.FixedTimeEqualsHex(providedCodeHash, _state.SetupCodeSha256))
            {
                AppendAuditLocked("anonymous", "setup.failed", username, "Invalid setup code", clientIp);
                SaveStateLocked();
                throw new ServerApiException(StatusCodes.Status401Unauthorized, "Invalid setup code.", "invalid_setup_code");
            }

            (string saltB64, string hashB64, int iterations) = PasswordHasher.HashPassword(password);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            _state.Owner = new OwnerAccountRecord(
                Username: username,
                PasswordSalt: saltB64,
                PasswordHash: hashB64,
                Iterations: iterations,
                CreatedAt: ManifestSerializer.FormatTimestampUtc(now));
            _state.SetupCodeSha256 = null;

            string sessionSecret = CreateSessionLocked(username, now);
            AppendAuditLocked(username, "setup.owner_created", username, "Initial owner account created", clientIp);
            SaveStateLocked();

            return (new AuthStatusResponse(SetupRequired: false, Authenticated: true, Username: username), sessionSecret);
        }
    }

    public (AuthStatusResponse Status, string SessionSecret) Login(LoginRequest request, string clientIp)
    {
        if (request is null)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Request body is required.", "bad_request");
        }

        string username = request.Username?.Trim() ?? string.Empty;
        string password = request.Password ?? string.Empty;

        OwnerAccountRecord? ownerSnapshot;
        lock (_stateLock)
        {
            ownerSnapshot = _state.Owner;
        }

        if (ownerSnapshot is null)
        {
            PasswordHasher.PerformDummyVerify(password);
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Initial owner setup is required before signing in.", "setup_required");
        }

        bool usernameMatches = string.Equals(username, ownerSnapshot.Username, StringComparison.Ordinal);
        bool passwordMatches = PasswordHasher.VerifyPassword(
            password,
            ownerSnapshot.PasswordSalt,
            ownerSnapshot.PasswordHash,
            ownerSnapshot.Iterations);

        if (!usernameMatches || !passwordMatches)
        {
            lock (_stateLock)
            {
                AppendAuditLocked(string.IsNullOrEmpty(username) ? "anonymous" : username, "auth.login_failed", ownerSnapshot.Username, "Invalid credentials", clientIp);
                SaveStateLocked();
            }

            throw new ServerApiException(StatusCodes.Status401Unauthorized, "Invalid username or password.", "invalid_credentials");
        }

        lock (_stateLock)
        {
            if (_state.Owner is null)
            {
                throw new ServerApiException(StatusCodes.Status400BadRequest, "Initial owner setup is required.", "setup_required");
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            PruneExpiredSessionsLocked(now);
            string sessionSecret = CreateSessionLocked(_state.Owner.Username, now);
            AppendAuditLocked(_state.Owner.Username, "auth.login", _state.Owner.Username, "Session created", clientIp);
            SaveStateLocked();

            return (new AuthStatusResponse(SetupRequired: false, Authenticated: true, Username: _state.Owner.Username), sessionSecret);
        }
    }

    public void Logout(string? rawCookie, string clientIp)
    {
        if (string.IsNullOrWhiteSpace(rawCookie))
        {
            return;
        }

        string cookieHash = Sha256Helper.ComputeUtf8Hex(rawCookie.Trim());
        lock (_stateLock)
        {
            int idx = _state.Sessions.FindIndex(s => Sha256Helper.FixedTimeEqualsHex(s.SessionSha256, cookieHash));
            if (idx >= 0)
            {
                string username = _state.Sessions[idx].Username;
                _state.Sessions.RemoveAt(idx);
                AppendAuditLocked(username, "auth.logout", username, "Session terminated", clientIp);
                SaveStateLocked();
            }
        }
    }

    // -------------------------------------------------------------------------
    // Overview & Blobs
    // -------------------------------------------------------------------------

    public ServerOverviewResponse GetOverview()
    {
        (int blobCount, long blobStorageBytes) = GetBlobStorageStats();

        lock (_stateLock)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            int activePublisherCount = _state.Publishers.Count(static p => p.RevokedAt is null);
            int activeTokenCount = _state.Tokens.Count(t => IsTokenActive(t, now));
            IReadOnlyList<ReleaseSummaryDto> releases = GetSortedReleaseSummariesLocked();

            return new ServerOverviewResponse(
                ServerVersion: BlrConstants.ProgramVersion,
                ActiveVersion: _state.ActiveVersion,
                ReleaseCount: _state.Releases.Count,
                BlobCount: blobCount,
                BlobStorageBytes: blobStorageBytes,
                PublisherCount: activePublisherCount,
                ActiveTokenCount: activeTokenCount,
                Releases: releases);
        }
    }

    public MissingBlobsResponse FindMissingBlobs(MissingBlobsRequest request)
    {
        if (request?.Hashes is null)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Request 'hashes' array is required.", "bad_request");
        }

        if (request.Hashes.Count > 10_000)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Too many hashes in single request (maximum 10,000).", "too_many_hashes");
        }

        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int presentCount = 0;

        foreach (string? rawHash in request.Hashes)
        {
            if (!Sha256Helper.IsValidHexSha256(rawHash, allowUppercase: true))
            {
                throw new ServerApiException(
                    StatusCodes.Status400BadRequest,
                    $"Invalid SHA-256 hex digest '{rawHash}'. Expected 64 hexadecimal characters.",
                    "invalid_sha256");
            }

            string normalized = rawHash.ToLowerInvariant();
            if (!seen.Add(normalized))
            {
                continue;
            }

            string blobPath = GetBlobFilePath(normalized);
            if (File.Exists(blobPath))
            {
                presentCount++;
            }
            else
            {
                missing.Add(normalized);
            }
        }

        return new MissingBlobsResponse(missing, presentCount);
    }

    public async Task<BlobUploadResult> StoreBlobStreamAsync(
        string expectedSha256,
        Stream bodyStream,
        CancellationToken cancellationToken)
    {
        if (!Sha256Helper.IsValidHexSha256(expectedSha256, allowUppercase: false))
        {
            throw new ServerApiException(
                StatusCodes.Status400BadRequest,
                $"Invalid SHA-256 digest '{expectedSha256}'. Expected 64 lowercase hexadecimal characters.",
                "invalid_sha256");
        }

        ArgumentNullException.ThrowIfNull(bodyStream);

        string tempPath = Path.Combine(_tmpDir, $"upload-{Guid.NewGuid():N}.tmp");
        long totalBytes = 0;

        try
        {
            using var incrementalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];

            await using (var tempFile = new FileStream(
                             tempPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 81920,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (true)
                {
                    int read = await bodyStream.ReadAsync(buffer, cancellationToken);
                    if (read <= 0)
                    {
                        break;
                    }

                    totalBytes += read;
                    if (totalBytes > ServerOptions.MaxBlobUploadBytes)
                    {
                        throw new ServerApiException(
                            StatusCodes.Status413PayloadTooLarge,
                            $"Blob upload exceeds maximum allowed size of {ServerOptions.MaxBlobUploadBytes} bytes.",
                            "payload_too_large");
                    }

                    incrementalHash.AppendData(buffer.AsSpan(0, read));
                    await tempFile.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                await tempFile.FlushAsync(cancellationToken);
            }

            string actualSha256 = Convert.ToHexStringLower(incrementalHash.GetHashAndReset());
            if (!Sha256Helper.FixedTimeEqualsHex(actualSha256, expectedSha256))
            {
                throw new ServerApiException(
                    StatusCodes.Status400BadRequest,
                    $"Uploaded content SHA-256 '{actualSha256}' does not match URL digest '{expectedSha256}'.",
                    "sha256_mismatch");
            }

            string blobPath = GetBlobFilePath(expectedSha256);
            string blobBucketDir = Path.GetDirectoryName(blobPath)!;
            Directory.CreateDirectory(blobBucketDir);

            var existingInfo = new FileInfo(blobPath);
            if (existingInfo.Exists && existingInfo.Length == totalBytes)
            {
                return new BlobUploadResult(expectedSha256, totalBytes, AlreadyExisted: true);
            }

            try
            {
                File.Move(tempPath, blobPath, overwrite: false);
                return new BlobUploadResult(expectedSha256, totalBytes, AlreadyExisted: false);
            }
            catch (IOException) when (File.Exists(blobPath))
            {
                return new BlobUploadResult(expectedSha256, totalBytes, AlreadyExisted: true);
            }
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    // -------------------------------------------------------------------------
    // Releases (Preview, List, Detail, Publish, Activate)
    // -------------------------------------------------------------------------

    public PreviewReleaseResponse CreateReleasePreview(PreviewReleaseRequest request)
    {
        if (request is null)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Request body is required.", "bad_request");
        }

        if (!ReleaseVersion.IsValid(request.Version))
        {
            throw new ServerApiException(
                StatusCodes.Status400BadRequest,
                $"Invalid release version '{request.Version}'. Expected 'v140-build-vMAJOR.MINOR.PATCH' without leading zeros.",
                "invalid_version");
        }

        lock (_stateLock)
        {
            if (_envelopesByVersion.ContainsKey(request.Version))
            {
                throw new ServerApiException(
                    StatusCodes.Status409Conflict,
                    $"Release '{request.Version}' has already been published.",
                    "version_exists");
            }
        }

        ClientReleaseManifest manifest;
        try
        {
            manifest = ManifestSerializer.CreateManifest(
                request.Version,
                request.Files ?? [],
                request.Notes);
        }
        catch (AllowlistViolationException ex)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, ex.Message, "allowlist_violation", ex);
        }
        catch (ManifestVerificationException ex)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, ex.Message, "invalid_manifest", ex);
        }

        EnsureAllBlobsPresentOnDisk(manifest.Files);

        string canonicalManifestJson = ManifestSerializer.SerializeCanonicalManifest(manifest);
        return new PreviewReleaseResponse(canonicalManifestJson);
    }

    public IReadOnlyList<ReleaseSummaryDto> GetReleases()
    {
        lock (_stateLock)
        {
            return GetSortedReleaseSummariesLocked();
        }
    }

    public ReleaseDetailDto GetReleaseDetail(string version)
    {
        if (!ReleaseVersion.IsValid(version))
        {
            throw new ServerApiException(
                StatusCodes.Status404NotFound,
                $"Release '{version}' was not found.",
                "release_not_found");
        }

        lock (_stateLock)
        {
            PublishedReleaseRecord? record = _state.Releases.FirstOrDefault(
                r => string.Equals(r.Version, version, StringComparison.Ordinal));
            SignedReleaseEnvelope? envelope = _envelopesByVersion.GetValueOrDefault(version);

            if (record is null || envelope is null)
            {
                throw new ServerApiException(
                    StatusCodes.Status404NotFound,
                    $"Release '{version}' was not found.",
                    "release_not_found");
            }

            return new ReleaseDetailDto(
                Version: record.Version,
                Notes: record.Notes,
                BuiltAt: record.BuiltAt,
                PublishedAt: record.PublishedAt,
                PublishedBy: record.PublishedBy,
                IsActive: string.Equals(record.Version, _state.ActiveVersion, StringComparison.Ordinal),
                TotalBytes: record.TotalBytes,
                Envelope: envelope);
        }
    }

    public ReleaseDetailDto PublishRelease(
        PublishReleaseRequest request,
        AuthenticatedActor actor,
        string clientIp)
    {
        if (request is null)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Request body is required.", "bad_request");
        }

        if (string.IsNullOrWhiteSpace(request.SignedManifest))
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "signed_manifest is required.", "invalid_manifest");
        }

        if (request.Signature is null)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "signature block is required.", "invalid_signature");
        }

        string[] activeTrustedPublicKeys;
        lock (_stateLock)
        {
            activeTrustedPublicKeys = _state.Publishers
                .Where(static p => p.RevokedAt is null)
                .Select(static p => p.PublicKey)
                .ToArray();
        }

        if (activeTrustedPublicKeys.Length == 0)
        {
            throw new ServerApiException(
                StatusCodes.Status400BadRequest,
                "No active publisher public keys are registered on this server. Register a publisher key first.",
                "no_trusted_publishers");
        }

        DateTimeOffset publishedAt = DateTimeOffset.UtcNow;
        SignedReleaseEnvelope envelope;
        ClientReleaseManifest innerManifest;
        try
        {
            envelope = ManifestSerializer.CreateEnvelopeFromPreSigned(
                request.SignedManifest,
                request.Signature,
                activeTrustedPublicKeys,
                publishedAt);
            innerManifest = ManifestVerifier.ParseAndValidateManifestJson(envelope.SignedManifest);
        }
        catch (SignatureVerificationException ex)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, ex.Message, "invalid_signature", ex);
        }
        catch (AllowlistViolationException ex)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, ex.Message, "allowlist_violation", ex);
        }
        catch (ManifestVerificationException ex)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, ex.Message, "invalid_manifest", ex);
        }

        EnsureAllBlobsPresentOnDisk(envelope.Files);

        long totalBytes = envelope.Files.Sum(static f => f.Size);
        string releaseFilePath = GetReleaseFilePath(envelope.Version);
        string serializedEnvelope = ManifestSerializer.SerializeEnvelope(envelope, indented: true) + "\n";

        lock (_stateLock)
        {
            if (_envelopesByVersion.ContainsKey(envelope.Version) ||
                _state.Releases.Any(r => string.Equals(r.Version, envelope.Version, StringComparison.Ordinal)))
            {
                throw new ServerApiException(
                    StatusCodes.Status409Conflict,
                    $"Release '{envelope.Version}' already exists and cannot be overwritten.",
                    "version_exists");
            }

            WriteTextAtomically(releaseFilePath, serializedEnvelope, restrictPermissions: false);

            var record = new PublishedReleaseRecord(
                Version: envelope.Version,
                Notes: envelope.Notes,
                BuiltAt: innerManifest.BuiltAt,
                PublishedAt: envelope.PublishedAt,
                PublishedBy: actor.DisplayName,
                KeyFingerprint: envelope.Signature.KeyFingerprint,
                FileCount: envelope.Files.Count,
                TotalBytes: totalBytes);

            _state.Releases.Add(record);
            _envelopesByVersion[envelope.Version] = envelope;

            if (request.Activate)
            {
                _state.ActiveVersion = envelope.Version;
                _activeVersionSnapshot = envelope.Version;
            }

            RebuildReferencedBlobsLocked();

            AppendAuditLocked(
                actor.DisplayName,
                "release.publish",
                envelope.Version,
                $"files={envelope.Files.Count}, bytes={totalBytes}, active={request.Activate}, key={envelope.Signature.KeyFingerprint}",
                clientIp);

            SaveStateLocked();

            bool isActive = string.Equals(envelope.Version, _state.ActiveVersion, StringComparison.Ordinal);
            return new ReleaseDetailDto(
                Version: record.Version,
                Notes: record.Notes,
                BuiltAt: record.BuiltAt,
                PublishedAt: record.PublishedAt,
                PublishedBy: record.PublishedBy,
                IsActive: isActive,
                TotalBytes: totalBytes,
                Envelope: envelope);
        }
    }

    public ReleaseSummaryDto SetActiveRelease(
        SetActiveReleaseRequest request,
        AuthenticatedActor actor,
        string clientIp)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Version))
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Target 'version' is required.", "invalid_version");
        }

        string targetVersion = request.Version.Trim();
        if (!ReleaseVersion.IsValid(targetVersion))
        {
            throw new ServerApiException(
                StatusCodes.Status400BadRequest,
                $"Invalid release version '{targetVersion}'.",
                "invalid_version");
        }

        SignedReleaseEnvelope? envelope;
        lock (_stateLock)
        {
            envelope = _envelopesByVersion.GetValueOrDefault(targetVersion);
        }

        if (envelope is null)
        {
            throw new ServerApiException(
                StatusCodes.Status404NotFound,
                $"Release '{targetVersion}' is not published on this server.",
                "release_not_found");
        }

        EnsureAllBlobsPresentOnDisk(envelope.Files);

        lock (_stateLock)
        {
            PublishedReleaseRecord? record = _state.Releases.FirstOrDefault(
                r => string.Equals(r.Version, targetVersion, StringComparison.Ordinal));
            if (record is null)
            {
                throw new ServerApiException(
                    StatusCodes.Status404NotFound,
                    $"Release '{targetVersion}' is not published on this server.",
                    "release_not_found");
            }

            string? previousVersion = _state.ActiveVersion;
            _state.ActiveVersion = targetVersion;
            _activeVersionSnapshot = targetVersion;

            AppendAuditLocked(
                actor.DisplayName,
                "release.activate",
                targetVersion,
                $"previous={previousVersion ?? "none"}",
                clientIp);

            SaveStateLocked();
            return record.ToSummary(_state.ActiveVersion);
        }
    }

    // -------------------------------------------------------------------------
    // Publishers, Tokens & Audit (Owner / Admin Scope)
    // -------------------------------------------------------------------------

    public IReadOnlyList<PublisherDto> GetPublishers()
    {
        lock (_stateLock)
        {
            return _state.Publishers
                .OrderByDescending(static p => p.CreatedAt, StringComparer.Ordinal)
                .Select(static p => p.ToDto())
                .ToArray();
        }
    }

    public PublisherDto RegisterPublisher(
        RegisterPublisherRequest request,
        AuthenticatedActor actor,
        string clientIp)
    {
        if (request is null)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Request body is required.", "bad_request");
        }

        string name = request.Name?.Trim() ?? string.Empty;
        string publicKeyB64 = request.PublicKey?.Trim() ?? string.Empty;

        if (name.Length is < 1 or > 80 || name.Any(char.IsControl))
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Publisher name must be 1 to 80 characters.", "invalid_name");
        }

        byte[] rawPublicKey;
        try
        {
            rawPublicKey = Ed25519Signing.DecodePublicKeyBase64(publicKeyB64);
        }
        catch (SignatureVerificationException ex)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, ex.Message, "invalid_public_key", ex);
        }

        string canonicalPublicKey = Convert.ToBase64String(rawPublicKey);
        string fingerprint = Ed25519Signing.ComputeFingerprint(rawPublicKey);

        lock (_stateLock)
        {
            if (_state.Publishers.Any(p => p.RevokedAt is null && string.Equals(p.Fingerprint, fingerprint, StringComparison.Ordinal)))
            {
                throw new ServerApiException(
                    StatusCodes.Status409Conflict,
                    $"Publisher key '{fingerprint}' is already registered and active.",
                    "publisher_exists");
            }

            var record = new PublisherKeyRecord
            {
                Id = PasswordHasher.GenerateShortId(),
                Name = name,
                PublicKey = canonicalPublicKey,
                Fingerprint = fingerprint,
                CreatedAt = ManifestSerializer.FormatTimestampUtc(DateTimeOffset.UtcNow),
                CreatedBy = actor.DisplayName
            };

            _state.Publishers.Add(record);
            AppendAuditLocked(actor.DisplayName, "publisher.register", fingerprint, $"name={name}, id={record.Id}", clientIp);
            SaveStateLocked();

            return record.ToDto();
        }
    }

    public PublisherDto RevokePublisher(
        string id,
        AuthenticatedActor actor,
        string clientIp)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Publisher id is required.", "bad_request");
        }

        lock (_stateLock)
        {
            PublisherKeyRecord? record = _state.Publishers.FirstOrDefault(
                p => string.Equals(p.Id, id.Trim(), StringComparison.Ordinal));
            if (record is null)
            {
                throw new ServerApiException(StatusCodes.Status404NotFound, $"Publisher '{id}' not found.", "publisher_not_found");
            }

            if (record.RevokedAt is null)
            {
                record.RevokedAt = ManifestSerializer.FormatTimestampUtc(DateTimeOffset.UtcNow);
                AppendAuditLocked(actor.DisplayName, "publisher.revoke", record.Fingerprint, $"name={record.Name}, id={record.Id}", clientIp);
                SaveStateLocked();
            }

            return record.ToDto();
        }
    }

    public IReadOnlyList<TokenSummaryDto> GetTokens()
    {
        lock (_stateLock)
        {
            return _state.Tokens
                .OrderByDescending(static t => t.CreatedAt, StringComparer.Ordinal)
                .Select(static t => t.ToSummary())
                .ToArray();
        }
    }

    public CreateTokenResponse CreateToken(
        CreateTokenRequest request,
        AuthenticatedActor actor,
        string clientIp)
    {
        if (request is null)
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Request body is required.", "bad_request");
        }

        string name = request.Name?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 80 || name.Any(char.IsControl))
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Token name must be 1 to 80 characters.", "invalid_name");
        }

        var normalizedScopes = new List<string>();
        if (request.Scopes is { Count: > 0 })
        {
            foreach (string rawScope in request.Scopes)
            {
                string s = rawScope?.Trim().ToLowerInvariant() ?? string.Empty;
                if (!ValidTokenScopes.Contains(s))
                {
                    throw new ServerApiException(
                        StatusCodes.Status400BadRequest,
                        $"Unsupported token scope '{rawScope}'. Valid scopes: publish, admin, read.",
                        "invalid_scope");
                }

                if (!normalizedScopes.Contains(s, StringComparer.Ordinal))
                {
                    normalizedScopes.Add(s);
                }
            }
        }

        if (normalizedScopes.Count == 0)
        {
            normalizedScopes.Add("publish");
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string? expiresAt = null;
        if (request.ExpiresInDays is { } days)
        {
            if (days is < 1 or > 3650)
            {
                throw new ServerApiException(
                    StatusCodes.Status400BadRequest,
                    "expires_in_days must be between 1 and 3650.",
                    "invalid_expiry");
            }

            expiresAt = ManifestSerializer.FormatTimestampUtc(now.AddDays(days));
        }

        string rawSecret = PasswordHasher.GenerateApiBearerToken();
        string tokenSha256 = Sha256Helper.ComputeUtf8Hex(rawSecret);
        string tokenPrefix = rawSecret[..12];

        lock (_stateLock)
        {
            var record = new ApiTokenRecord
            {
                Id = PasswordHasher.GenerateShortId(),
                Name = name,
                TokenPrefix = tokenPrefix,
                TokenSha256 = tokenSha256,
                Scopes = normalizedScopes,
                CreatedAt = ManifestSerializer.FormatTimestampUtc(now),
                CreatedBy = actor.DisplayName,
                ExpiresAt = expiresAt
            };

            _state.Tokens.Add(record);
            AppendAuditLocked(
                actor.DisplayName,
                "token.create",
                record.Id,
                $"name={name}, scopes={string.Join(',', normalizedScopes)}",
                clientIp);
            SaveStateLocked();

            return new CreateTokenResponse(rawSecret, record.ToSummary());
        }
    }

    public TokenSummaryDto RevokeToken(
        string id,
        AuthenticatedActor actor,
        string clientIp)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ServerApiException(StatusCodes.Status400BadRequest, "Token id is required.", "bad_request");
        }

        lock (_stateLock)
        {
            ApiTokenRecord? record = _state.Tokens.FirstOrDefault(
                t => string.Equals(t.Id, id.Trim(), StringComparison.Ordinal));
            if (record is null)
            {
                throw new ServerApiException(StatusCodes.Status404NotFound, $"Token '{id}' not found.", "token_not_found");
            }

            if (record.RevokedAt is null)
            {
                record.RevokedAt = ManifestSerializer.FormatTimestampUtc(DateTimeOffset.UtcNow);
                AppendAuditLocked(actor.DisplayName, "token.revoke", record.Id, $"name={record.Name}", clientIp);
                SaveStateLocked();
            }

            return record.ToSummary();
        }
    }

    public IReadOnlyList<AuditEntryDto> GetAuditEntries(int limit = DefaultReturnedAuditEntries)
    {
        int capped = Math.Clamp(limit, 1, DefaultReturnedAuditEntries);
        lock (_stateLock)
        {
            return _state.Audit
                .OrderByDescending(static a => a.Id)
                .Take(capped)
                .ToArray();
        }
    }

    // -------------------------------------------------------------------------
    // Internal Helpers
    // -------------------------------------------------------------------------

    private AuthenticatedActor? AuthenticateSessionCookie(string rawCookie)
    {
        string cookieHash = Sha256Helper.ComputeUtf8Hex(rawCookie);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        lock (_stateLock)
        {
            if (_state.Owner is null)
            {
                return null;
            }

            foreach (SessionRecord session in _state.Sessions)
            {
                if (!Sha256Helper.FixedTimeEqualsHex(session.SessionSha256, cookieHash))
                {
                    continue;
                }

                if (DateTimeOffset.TryParse(session.ExpiresAt, out DateTimeOffset expiresAt) && expiresAt <= now)
                {
                    return null;
                }

                return new AuthenticatedActor(
                    DisplayName: session.Username,
                    IsOwnerSession: true,
                    Scopes: ValidTokenScopes);
            }

            return null;
        }
    }

    private AuthenticatedActor? AuthenticateBearerToken(string rawToken)
    {
        string tokenHash = Sha256Helper.ComputeUtf8Hex(rawToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        lock (_stateLock)
        {
            foreach (ApiTokenRecord token in _state.Tokens)
            {
                if (!Sha256Helper.FixedTimeEqualsHex(token.TokenSha256, tokenHash))
                {
                    continue;
                }

                if (!IsTokenActive(token, now))
                {
                    return null;
                }

                bool shouldPersistLastUsed = true;
                if (!string.IsNullOrEmpty(token.LastUsedAt) &&
                    DateTimeOffset.TryParse(token.LastUsedAt, out DateTimeOffset lastUsed) &&
                    (now - lastUsed) < TimeSpan.FromMinutes(1))
                {
                    shouldPersistLastUsed = false;
                }

                if (shouldPersistLastUsed)
                {
                    token.LastUsedAt = ManifestSerializer.FormatTimestampUtc(now);
                    SaveStateLocked();
                }

                return new AuthenticatedActor(
                    DisplayName: $"token:{token.Name}",
                    IsOwnerSession: false,
                    Scopes: token.Scopes.ToHashSet(StringComparer.Ordinal));
            }

            return null;
        }
    }

    private static bool IsTokenActive(ApiTokenRecord token, DateTimeOffset now)
    {
        if (token.RevokedAt is not null)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(token.ExpiresAt) &&
            DateTimeOffset.TryParse(token.ExpiresAt, out DateTimeOffset expiresAt) &&
            expiresAt <= now)
        {
            return false;
        }

        return true;
    }

    private string CreateSessionLocked(string username, DateTimeOffset now)
    {
        string secret = PasswordHasher.GenerateSessionSecret();
        var record = new SessionRecord(
            SessionSha256: Sha256Helper.ComputeUtf8Hex(secret),
            Username: username,
            CreatedAt: ManifestSerializer.FormatTimestampUtc(now),
            ExpiresAt: ManifestSerializer.FormatTimestampUtc(now.Add(SessionLifetime)));

        _state.Sessions.Add(record);
        return secret;
    }

    private void PruneExpiredSessionsLocked(DateTimeOffset now)
    {
        _state.Sessions.RemoveAll(s =>
            !DateTimeOffset.TryParse(s.ExpiresAt, out DateTimeOffset expiresAt) || expiresAt <= now);
    }

    private void LoadPublishedEnvelopesLocked()
    {
        _envelopesByVersion = new Dictionary<string, SignedReleaseEnvelope>(StringComparer.Ordinal);

        var validRecords = new List<PublishedReleaseRecord>(_state.Releases.Count);
        foreach (PublishedReleaseRecord record in _state.Releases)
        {
            if (!ReleaseVersion.IsValid(record.Version))
            {
                continue;
            }

            string releasePath = GetReleaseFilePath(record.Version);
            if (!File.Exists(releasePath))
            {
                _logger.LogWarning("Release file missing on disk for version {Version} at {Path}.", record.Version, releasePath);
                continue;
            }

            try
            {
                string json = File.ReadAllText(releasePath, Encoding.UTF8);
                SignedReleaseEnvelope envelope = ManifestSerializer.DeserializeEnvelope(json);
                _envelopesByVersion[record.Version] = envelope;
                validRecords.Add(record);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load stored release envelope {Version}.", record.Version);
            }
        }

        _state.Releases = validRecords;
        if (_state.ActiveVersion is not null && !_envelopesByVersion.ContainsKey(_state.ActiveVersion))
        {
            _state.ActiveVersion = null;
        }

        _activeVersionSnapshot = _state.ActiveVersion;
        RebuildReferencedBlobsLocked();
    }

    private void RebuildReferencedBlobsLocked()
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (SignedReleaseEnvelope envelope in _envelopesByVersion.Values)
        {
            foreach (ManifestFileEntry file in envelope.Files)
            {
                referenced.Add(file.Sha256);
            }
        }

        _referencedBlobHashes = referenced.ToFrozenSet(StringComparer.Ordinal);
    }

    private IReadOnlyList<ReleaseSummaryDto> GetSortedReleaseSummariesLocked()
    {
        string? active = _state.ActiveVersion;
        return _state.Releases
            .OrderByDescending(static r => ReleaseVersion.TryParse(r.Version, out ReleaseVersion? parsed) ? parsed : null)
            .Select(r => r.ToSummary(active))
            .ToArray();
    }

    private void EnsureAllBlobsPresentOnDisk(IReadOnlyList<ManifestFileEntry> files)
    {
        foreach (ManifestFileEntry entry in files)
        {
            string blobPath = GetBlobFilePath(entry.Sha256);
            var info = new FileInfo(blobPath);
            if (!info.Exists)
            {
                throw new ServerApiException(
                    StatusCodes.Status400BadRequest,
                    $"Referenced blob '{entry.Sha256}' for path '{entry.Path}' has not been uploaded.",
                    "missing_blob");
            }

            if (info.Length != entry.Size)
            {
                throw new ServerApiException(
                    StatusCodes.Status400BadRequest,
                    $"Blob size mismatch for '{entry.Path}' ({entry.Sha256}): expected {entry.Size} bytes, found {info.Length} bytes.",
                    "blob_size_mismatch");
            }
        }
    }

    private (int Count, long TotalBytes) GetBlobStorageStats()
    {
        if (!Directory.Exists(_blobsDir))
        {
            return (0, 0L);
        }

        int count = 0;
        long totalBytes = 0L;
        foreach (string filePath in Directory.EnumerateFiles(_blobsDir, "*", SearchOption.AllDirectories))
        {
            string fileName = Path.GetFileName(filePath);
            if (!Sha256Helper.IsValidHexSha256(fileName, allowUppercase: false))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(filePath);
                if (info.Exists)
                {
                    count++;
                    totalBytes += info.Length;
                }
            }
            catch (IOException)
            {
                // Ignore transient file races.
            }
        }

        return (count, totalBytes);
    }

    private void AppendAuditLocked(string actor, string action, string? target, string? detail, string? ipAddress)
    {
        long id = _state.NextAuditId++;
        var entry = new AuditEntryDto(
            Id: id,
            Timestamp: ManifestSerializer.FormatTimestampUtc(DateTimeOffset.UtcNow),
            Actor: actor,
            Action: action,
            Target: target,
            Detail: detail,
            IpAddress: ipAddress);

        _state.Audit.Add(entry);
        if (_state.Audit.Count > MaxStoredAuditEntries)
        {
            int overflow = _state.Audit.Count - MaxStoredAuditEntries;
            _state.Audit.RemoveRange(0, overflow);
        }
    }

    private void SaveStateLocked()
    {
        string json = JsonSerializer.Serialize(_state, ProtocolJson.IndentedOptions) + "\n";
        WriteTextAtomically(_stateFilePath, json, restrictPermissions: true);
    }

    private void WriteTextAtomically(string destinationPath, string content, bool restrictPermissions)
    {
        Directory.CreateDirectory(_tmpDir);
        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string tempPath = Path.Combine(_tmpDir, $"state-{Guid.NewGuid():N}.tmp");
        try
        {
            FileStream fs = restrictPermissions && !OperatingSystem.IsWindows()
                ? new FileStream(tempPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                })
                : new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);

            using (fs)
            using (var writer = new StreamWriter(fs, Utf8NoBom))
            {
                writer.Write(content);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            if (restrictPermissions && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private void CleanupTempDirectory()
    {
        if (!Directory.Exists(_tmpDir))
        {
            return;
        }

        foreach (string tempFile in Directory.EnumerateFiles(_tmpDir, "*.tmp", SearchOption.TopDirectoryOnly))
        {
            TryDeleteFile(tempFile);
        }
    }

    private string GetBlobFilePath(string lowercaseSha256)
        => Path.Combine(_blobsDir, lowercaseSha256[..2], lowercaseSha256);

    private string GetReleaseFilePath(string version)
        => Path.Combine(_releasesDir, $"{version}.json");

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
