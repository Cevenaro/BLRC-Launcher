using System.Globalization;
using System.Text;
using System.Text.Json;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Cli;

/// <summary>
/// Testable programmatic entry point for the <c>BlrClientUpdate.Cli</c> operator tool.
/// </summary>
public static class CliApp
{
    /// <summary>
    /// Executes a CLI command using process environment variables and a fresh <see cref="HttpClient"/> when network calls are required.
    /// </summary>
    public static Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct = default)
        => RunAsync(args, stdout, stderr, httpClient: null, getEnvironmentVariable: null, ct);

    /// <summary>
    /// Executes a CLI command using an optional caller-supplied <paramref name="httpClient"/> (for example an in-memory <c>TestServer</c> client).
    /// The caller retains ownership of <paramref name="httpClient"/> and it is not disposed by <see cref="RunAsync(string[], TextWriter, TextWriter, HttpClient?, CancellationToken)"/>.
    /// </summary>
    public static Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        HttpClient? httpClient,
        CancellationToken ct = default)
        => RunAsync(args, stdout, stderr, httpClient, getEnvironmentVariable: null, ct);

    /// <summary>
    /// Executes a CLI command with optional <see cref="HttpClient"/> and environment variable lookup overrides for isolated testing.
    /// </summary>
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        HttpClient? httpClient,
        Func<string, string?>? getEnvironmentVariable,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        Func<string, string?> env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;

        try
        {
            ParsedCommandLine parsed = ParsedCommandLine.Parse(args);

            if (parsed.VersionRequested)
            {
                await stdout.WriteLineAsync($"BlrClientUpdate.Cli {BlrConstants.ProgramVersion}").ConfigureAwait(false);
                return 0;
            }

            if (parsed.HelpRequested || parsed.Command is null or "help")
            {
                await PrintUsageAsync(stdout).ConfigureAwait(false);
                return 0;
            }

            return parsed.Command switch
            {
                "keygen" => await ExecuteKeygenAsync(parsed, stdout, env).ConfigureAwait(false),
                "pubkey" => await ExecutePubkeyAsync(parsed, stdout, env).ConfigureAwait(false),
                "add-server" => await ExecuteAddServerAsync(parsed, stdout, env).ConfigureAwait(false),
                "scan" => await ExecuteScanAsync(parsed, stdout, ct).ConfigureAwait(false),
                "build-envelope" => await ExecuteBuildEnvelopeAsync(parsed, stdout, env, ct).ConfigureAwait(false),
                "push" => await ExecutePushAsync(parsed, stdout, httpClient, env, ct).ConfigureAwait(false),
                "mod-push" => await ExecuteModPushAsync(parsed, stdout, httpClient, env, ct).ConfigureAwait(false),
                "status" => await ExecuteStatusAsync(parsed, stdout, httpClient, env, ct).ConfigureAwait(false),
                "activate" => await ExecuteActivateAsync(parsed, stdout, httpClient, env, ct).ConfigureAwait(false),
                _ => throw new CliUsageException($"Unknown command '{parsed.Command}'. Run with '--help' for usage.")
            };
        }
        catch (MapRefusedException ex)
        {
            await stderr.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
        catch (CliUsageException ex)
        {
            await stderr.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            return Failed(args);
        }
        catch (PublisherApiException ex)
        {
            await stderr.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            return Failed(args);
        }
        catch (ManifestVerificationException ex)
        {
            await stderr.WriteLineAsync($"Verification error: {ex.Message}").ConfigureAwait(false);
            return Failed(args);
        }
        catch (StockExeException ex)
        {
            await stderr.WriteLineAsync($"Stock BLR.exe error: {ex.Message}").ConfigureAwait(false);
            return Failed(args);
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            await stderr.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            return Failed(args);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await stderr.WriteLineAsync("Error: Operation canceled.").ConfigureAwait(false);
            return 130;
        }
    }

    /// <summary>A map that breaks the rules. Everything else that goes wrong in <c>mod-push</c> can work the next time.</summary>
    private sealed class MapRefusedException(string message) : Exception(message);

    private static int Failed(IReadOnlyList<string> args) => args.Contains("mod-push") ? 2 : 1;

    private static async Task<int> ExecuteKeygenAsync(
        ParsedCommandLine cmd,
        TextWriter stdout,
        Func<string, string?> env)
    {
        cmd.EnsureAllowedOptions("keygen", ["--out", "--key", "--force"]);

        string? explicitPath = cmd.GetOption("--out") ?? cmd.GetOption("--key");
        string? explicitHome = cmd.GetOption("--home");
        bool force = cmd.HasFlag("--force");

        string keyPath = OperatorConfigStore.ResolveKeyFilePath(explicitPath, explicitHome, env);
        if (File.Exists(keyPath) && !force)
        {
            throw new IOException($"Publisher key file already exists at '{keyPath}'. Pass --force to overwrite.");
        }

        string? parentDir = Path.GetDirectoryName(keyPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            OperatorConfigStore.EnsureSecureDirectory(parentDir);
        }

        PublisherKeyFile keyPair = Ed25519Signing.GenerateKeyPair();
        Ed25519Signing.SaveKeyFile(keyPath, keyPair);

        // Security invariant: NEVER print private_key!
        await stdout.WriteLineAsync($"Key file:    {keyPath}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Public key:  {keyPair.PublicKey}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Fingerprint: {keyPair.Fingerprint}").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ExecutePubkeyAsync(
        ParsedCommandLine cmd,
        TextWriter stdout,
        Func<string, string?> env)
    {
        cmd.EnsureAllowedOptions("pubkey", ["--key"]);

        string keyPath = OperatorConfigStore.ResolveKeyFilePath(
            cmd.GetOption("--key"),
            cmd.GetOption("--home"),
            env);

        PublisherKeyFile keyFile = Ed25519Signing.LoadKeyFile(keyPath);

        // Security invariant: NEVER print private_key!
        await stdout.WriteLineAsync($"Key file:    {keyPath}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Public key:  {keyFile.PublicKey}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Fingerprint: {keyFile.Fingerprint}").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ExecuteAddServerAsync(
        ParsedCommandLine cmd,
        TextWriter stdout,
        Func<string, string?> env)
    {
        cmd.EnsureAllowedOptions("add-server", ["--token", "--default"], maxPositionals: 2);

        if (cmd.Positionals.Count < 2)
        {
            throw new CliUsageException("Usage: add-server <name> <admin-url> --token <token> [--default]");
        }

        string name = cmd.Positionals[0];
        string adminUrl = cmd.Positionals[1];
        string? token = cmd.GetOption("--token") ?? env(OperatorConfigStore.TokenEnvVar);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new CliUsageException("Missing --token <token> (or BLR_CU_TOKEN) for 'add-server'.");
        }

        bool makeDefault = cmd.HasFlag("--default");
        string configPath = OperatorConfigStore.ResolveConfigFilePath(cmd.GetOption("--home"), env);
        OperatorConfigFile current = OperatorConfigStore.LoadConfig(configPath);
        OperatorConfigFile updated = OperatorConfigStore.UpsertServerProfile(current, name, adminUrl, token, makeDefault);
        OperatorConfigStore.SaveConfig(configPath, updated);

        SavedServerProfile saved = updated.Servers!.First(
            s => string.Equals(s.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
        bool isDefault = string.Equals(updated.DefaultServer, saved.Name, StringComparison.OrdinalIgnoreCase);

        // Security invariant: NEVER print bearer token!
        await stdout.WriteLineAsync(
                $"Saved server '{saved.Name}' -> {saved.Url} (default: {(isDefault ? "yes" : "no")}) in {configPath}")
            .ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ExecuteScanAsync(
        ParsedCommandLine cmd,
        TextWriter stdout,
        CancellationToken ct)
    {
        cmd.EnsureAllowedOptions("scan", ["--live", "--blr-ini", "--enforce-ini", "--no-auto-ini"]);

        string liveDir = cmd.GetRequiredOption(
            "--live",
            "Usage: scan --live <patches-live-dir> [--blr-ini <path>] [--enforce-ini] [--no-auto-ini]");
        LiveScanOptions scanOptions = BuildLiveScanOptions(cmd);

        LiveScanResult result = await LiveTreeScanner.ScanAsync(liveDir, scanOptions, ct).ConfigureAwait(false);

        await stdout.WriteLineAsync($"Source directory: {Path.GetFullPath(liveDir)}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Allowlisted files: {result.Files.Count}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Unique blobs:      {result.UniqueBlobCount}").ConfigureAwait(false);
        await stdout.WriteLineAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Total size:        {result.TotalBytes:N0} bytes ({PublisherClient.FormatByteSize(result.TotalBytes)})"))
            .ConfigureAwait(false);
        await stdout.WriteLineAsync($"Skipped refused:   {result.SkippedFiles.Count}").ConfigureAwait(false);

        if (result.SkippedFiles.Count > 0)
        {
            await stdout.WriteLineAsync().ConfigureAwait(false);
            await stdout.WriteLineAsync("Skipped refused files:").ConfigureAwait(false);
            foreach (SkippedRefusedFile skipped in result.SkippedFiles)
            {
                await stdout.WriteLineAsync($"  - {skipped.RelativePath}: {skipped.Reason}").ConfigureAwait(false);
            }
        }

        if (result.Files.Count > 0)
        {
            await stdout.WriteLineAsync().ConfigureAwait(false);
            await stdout.WriteLineAsync("Allowlisted manifest files:").ConfigureAwait(false);
            foreach (ManifestFileEntry entry in result.Files)
            {
                string shortHash = entry.Sha256.Length >= 12 ? entry.Sha256[..12] : entry.Sha256;
                string line = string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {entry.InstallMode,-10} {entry.Size,12:N0}  {shortHash}  {entry.Path}");
                await stdout.WriteLineAsync(line).ConfigureAwait(false);
            }
        }

        return 0;
    }

    private static async Task<int> ExecuteBuildEnvelopeAsync(
        ParsedCommandLine cmd,
        TextWriter stdout,
        Func<string, string?> env,
        CancellationToken ct)
    {
        cmd.EnsureAllowedOptions(
            "build-envelope",
            ["--live", "--version", "--out", "--notes", "--key", "--blr-ini", "--enforce-ini", "--no-auto-ini"]);

        string liveDir = cmd.GetRequiredOption(
            "--live",
            "Usage: build-envelope --live <dir> --version <v140-build-vMAJOR.MINOR.PATCH> --out <envelope.json>");
        string rawVersion = cmd.GetRequiredOption(
            "--version",
            "Usage: build-envelope --live <dir> --version <v140-build-vMAJOR.MINOR.PATCH> --out <envelope.json>");
        string outPath = cmd.GetRequiredOption(
            "--out",
            "Usage: build-envelope --live <dir> --version <v140-build-vMAJOR.MINOR.PATCH> --out <envelope.json>");

        ReleaseVersion parsedVersion = ReleaseVersion.Parse(rawVersion.Trim());
        string keyPath = OperatorConfigStore.ResolveKeyFilePath(cmd.GetOption("--key"), cmd.GetOption("--home"), env);
        PublisherKeyFile keyFile = Ed25519Signing.LoadKeyFile(keyPath);

        LiveScanOptions scanOptions = BuildLiveScanOptions(cmd);
        LiveScanResult scanResult = await LiveTreeScanner.ScanAsync(liveDir, scanOptions, ct).ConfigureAwait(false);

        ClientReleaseManifest manifest = ManifestSerializer.CreateManifest(
            parsedVersion.Value,
            scanResult.Files,
            cmd.GetOption("--notes"));
        SignedReleaseEnvelope envelope = ManifestSerializer.CreateSignedEnvelope(manifest, keyFile);

        string json = ManifestSerializer.SerializeEnvelope(envelope, indented: true) + "\n";
        ManifestVerifier.VerifyAndParseJson(json, keyFile.PublicKey);

        string fullOutPath = Path.GetFullPath(outPath);
        WriteTextFileAtomically(fullOutPath, json);

        await stdout.WriteLineAsync($"Envelope file:   {fullOutPath}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Version:         {envelope.Version}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Key fingerprint: {envelope.Signature.KeyFingerprint}").ConfigureAwait(false);
        await stdout.WriteLineAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Files:           {scanResult.Files.Count} ({scanResult.UniqueBlobCount} unique blobs, {PublisherClient.FormatByteSize(scanResult.TotalBytes)})"))
            .ConfigureAwait(false);
        if (scanResult.SkippedFiles.Count > 0)
        {
            await stdout.WriteLineAsync($"Skipped refused: {scanResult.SkippedFiles.Count}").ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> ExecutePushAsync(
        ParsedCommandLine cmd,
        TextWriter stdout,
        HttpClient? injectedHttpClient,
        Func<string, string?> env,
        CancellationToken ct)
    {
        cmd.EnsureAllowedOptions(
            "push",
            [
                "--live",
                "--version",
                "--notes",
                "--server",
                "--token",
                "--key",
                "--no-activate",
                "--blr-ini",
                "--enforce-ini",
                "--no-auto-ini"
            ]);

        string liveDir = cmd.GetRequiredOption(
            "--live",
            "Usage: push --live <patches-live-dir> [--version <v140-build-vMAJOR.MINOR.PATCH>] [--notes \"...\"] [--server <url-or-name>]");

        string? explicitVersion = cmd.GetOption("--version");
        if (!string.IsNullOrWhiteSpace(explicitVersion))
        {
            ReleaseVersion.Parse(explicitVersion.Trim());
        }

        string keyPath = OperatorConfigStore.ResolveKeyFilePath(cmd.GetOption("--key"), cmd.GetOption("--home"), env);
        PublisherKeyFile keyFile = Ed25519Signing.LoadKeyFile(keyPath);

        ResolvedServerTarget target = OperatorConfigStore.ResolveServerTarget(
            cmd.GetOption("--server"),
            cmd.GetOption("--token"),
            cmd.GetOption("--home"),
            injectedHttpClient,
            env);

        LiveScanOptions scanOptions = BuildLiveScanOptions(cmd);
        bool activate = !cmd.HasFlag("--no-activate");

        using OwnedHttpClientScope scope = CreateHttpClientScope(injectedHttpClient);
        var client = new PublisherClient(scope.Client, target.BearerToken, target.BaseUri);

        PushResult pushResult = await client.PushDirectoryAsync(
                new PushDirectoryOptions(
                    LiveDirectory: liveDir,
                    PublisherKey: keyFile,
                    Version: explicitVersion,
                    Notes: cmd.GetOption("--notes"),
                    Activate: activate,
                    ScanOptions: scanOptions),
                progressOutput: stdout,
                ct: ct)
            .ConfigureAwait(false);

        if (pushResult.SkippedFiles.Count > 0)
        {
            await stdout.WriteLineAsync(
                    $"Skipped {pushResult.SkippedFiles.Count} refused/non-allowlisted file(s) from source tree.")
                .ConfigureAwait(false);
        }

        await stdout.WriteLineAsync($"Published version: {pushResult.Version}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Key fingerprint:   {pushResult.KeyFingerprint}").ConfigureAwait(false);
        await stdout.WriteLineAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Manifest files:    {pushResult.FileCount} ({PublisherClient.FormatByteSize(pushResult.TotalBytes)})"))
            .ConfigureAwait(false);
        await stdout.WriteLineAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Blobs:             {pushResult.UploadedBlobCount} uploaded ({PublisherClient.FormatByteSize(pushResult.UploadedBytes)}), {pushResult.DeduplicatedBlobCount} deduplicated ({pushResult.TotalUniqueBlobs} unique)"))
            .ConfigureAwait(false);
        await stdout.WriteLineAsync(
                $"Active status:     {(pushResult.IsActive ? "active" : "inactive (--no-activate)")}")
            .ConfigureAwait(false);

        return 0;
    }

    private static async Task<int> ExecuteModPushAsync(
        ParsedCommandLine cmd,
        TextWriter stdout,
        HttpClient? injectedHttpClient,
        Func<string, string?> env,
        CancellationToken ct)
    {
        const string Usage = "Usage: mod-push (--folder <baked map folder> | --zip <file>) --id <id> --name <name> --version <version> --author <player name> " +
                             "[--description \"...\"] (--check | --key <map key file> [--out <file>])";
        cmd.EnsureAllowedOptions("mod-push", ["--folder", "--zip", "--id", "--name", "--version", "--author", "--description", "--check", "--out", "--key"]);
        bool checkOnly = cmd.HasFlag("--check");
        string? folder = cmd.GetOption("--folder"), zip = cmd.GetOption("--zip");
        if (folder is null == zip is null)
        {
            throw new CliUsageException(Usage);
        }

        string unpacked = Path.Combine(Path.GetTempPath(), $"blr-map-zip-{Guid.NewGuid():N}");
        try
        {
            ModPackage package;
            try
            {
                if (zip is not null)
                {
                    await ModPackage.UnpackAsync(zip, unpacked, ct).ConfigureAwait(false);
                }

                package = await ModPackage.ReadAsync(
                        folder ?? unpacked,
                        cmd.GetRequiredOption("--id", Usage),
                        cmd.GetRequiredOption("--name", Usage),
                        cmd.GetRequiredOption("--version", Usage),
                        cmd.GetRequiredOption("--author", Usage),
                        cmd.GetOption("--description") ?? string.Empty,
                        ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ManifestVerificationException or InvalidDataException)
            {
                throw new MapRefusedException(ex.Message);
            }

            if (checkOnly)
            {
                await stdout.WriteLineAsync($"OK: {package.Mod.Name} {package.Mod.Version}, {PublisherClient.FormatByteSize(package.Mod.Size)}").ConfigureAwait(false);
                return 0;
            }

            return await SignAndUploadAsync(cmd, package, stdout, injectedHttpClient, env, ct).ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(unpacked))
            {
                Directory.Delete(unpacked, recursive: true);
            }
        }
    }

    private static async Task<int> SignAndUploadAsync(
        ParsedCommandLine cmd,
        ModPackage package,
        TextWriter stdout,
        HttpClient? injectedHttpClient,
        Func<string, string?> env,
        CancellationToken ct)
    {
        string FromEnvironment(string name) => env(name) is { Length: > 0 } value
            ? value
            : throw new CliUsageException($"Set {name}. The help lists the variables of mod-push.");

        // Never the key of the game updates by default: nobody accepts a map that it signed.
        PublisherKeyFile key = Ed25519Signing.LoadKeyFile(cmd.GetOption("--key") ?? FromEnvironment("BLR_CU_MAP_KEY_PATH"));
        using OwnedHttpClientScope scope = CreateHttpClientScope(injectedHttpClient);
        var r2 = new R2Client(scope.Client, FromEnvironment("BLR_CU_R2_URL"), FromEnvironment("BLR_CU_R2_KEY_ID"), FromEnvironment("BLR_CU_R2_SECRET"));
        SignedMod signed = SignedMod.Create(package.Mod, key);

        foreach (ModPackageFile file in package.Files)
        {
            bool stored = await r2.UploadAsync(file, ct).ConfigureAwait(false);
            await stdout.WriteLineAsync(
                    $"{(stored ? "Uploaded" : "Already on R2")}: {file.File.Path} ({PublisherClient.FormatByteSize(file.File.Size)})")
                .ConfigureAwait(false);
        }

        string output = Path.GetFullPath(cmd.GetOption("--out") ?? $"{package.Mod.Id}.signed.json");
        WriteTextFileAtomically(output, JsonSerializer.Serialize(signed, ProtocolJson.IndentedOptions));
        await stdout.WriteLineAsync($"Signed: {package.Mod.Name} {package.Mod.Version} by {package.Mod.Author} ({signed.Signature.KeyFingerprint})").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Next, on the main server: tools/admin.py mod-add {output} <login of the author>").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ExecuteStatusAsync(
        ParsedCommandLine cmd,
        TextWriter stdout,
        HttpClient? injectedHttpClient,
        Func<string, string?> env,
        CancellationToken ct)
    {
        cmd.EnsureAllowedOptions("status", ["--server", "--token"]);

        ResolvedServerTarget target = OperatorConfigStore.ResolveServerTarget(
            cmd.GetOption("--server"),
            cmd.GetOption("--token"),
            cmd.GetOption("--home"),
            injectedHttpClient,
            env);

        using OwnedHttpClientScope scope = CreateHttpClientScope(injectedHttpClient);
        var client = new PublisherClient(scope.Client, target.BearerToken, target.BaseUri);
        ServerOverviewResponse overview = await client.GetOverviewAsync(ct).ConfigureAwait(false);

        string serverLabel = target.ProfileName is not null
            ? $"{target.ProfileName} ({OperatorConfigStore.FormatBaseUrl(target.BaseUri)})"
            : OperatorConfigStore.FormatBaseUrl(target.BaseUri);

        await stdout.WriteLineAsync($"Server:           {serverLabel} (server {overview.ServerVersion})").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Active version:   {overview.ActiveVersion ?? "(none)"}").ConfigureAwait(false);
        await stdout.WriteLineAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Blob store:       {overview.BlobCount} blob(s), {overview.BlobStorageBytes:N0} bytes ({PublisherClient.FormatByteSize(overview.BlobStorageBytes)})"))
            .ConfigureAwait(false);
        await stdout.WriteLineAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Publishers:       {overview.PublisherCount} (active API tokens: {overview.ActiveTokenCount})"))
            .ConfigureAwait(false);
        IReadOnlyList<ReleaseSummaryDto> releases = overview.Releases ?? [];
        await stdout.WriteLineAsync($"Releases ({releases.Count}):").ConfigureAwait(false);

        if (releases.Count == 0)
        {
            await stdout.WriteLineAsync("  (no releases published)").ConfigureAwait(false);
        }
        else
        {
            foreach (ReleaseSummaryDto rel in releases)
            {
                char marker = rel.IsActive ? '*' : ' ';
                string notesSuffix = string.IsNullOrWhiteSpace(rel.Notes) ? string.Empty : $" - {rel.Notes}";
                string row = string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {marker} {rel.Version,-20}  {rel.PublishedAt}  {rel.FileCount,4} files  {PublisherClient.FormatByteSize(rel.TotalBytes),10}  [{rel.KeyFingerprint}]{notesSuffix}");
                await stdout.WriteLineAsync(row).ConfigureAwait(false);
            }
        }

        return 0;
    }

    private static async Task<int> ExecuteActivateAsync(
        ParsedCommandLine cmd,
        TextWriter stdout,
        HttpClient? injectedHttpClient,
        Func<string, string?> env,
        CancellationToken ct)
    {
        cmd.EnsureAllowedOptions("activate", ["--version", "--server", "--token"], maxPositionals: 1);

        string? rawVersion = cmd.Positionals.Count > 0
            ? cmd.Positionals[0]
            : cmd.GetOption("--version");

        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            throw new CliUsageException("Usage: activate <v140-build-vMAJOR.MINOR.PATCH> [--server <url-or-name>] [--token <token>]");
        }

        ReleaseVersion parsedVersion = ReleaseVersion.Parse(rawVersion.Trim());
        ResolvedServerTarget target = OperatorConfigStore.ResolveServerTarget(
            cmd.GetOption("--server"),
            cmd.GetOption("--token"),
            cmd.GetOption("--home"),
            injectedHttpClient,
            env);

        using OwnedHttpClientScope scope = CreateHttpClientScope(injectedHttpClient);
        var client = new PublisherClient(scope.Client, target.BearerToken, target.BaseUri);
        string activated = await client.SetActiveReleaseAsync(parsedVersion.Value, ct).ConfigureAwait(false);

        await stdout.WriteLineAsync($"Active release: {activated}").ConfigureAwait(false);
        return 0;
    }

    private static LiveScanOptions BuildLiveScanOptions(ParsedCommandLine cmd)
    {
        string? blrIniPath = cmd.GetOption("--blr-ini");
        bool enforceIni = cmd.HasFlag("--enforce-ini");
        bool noAutoIni = cmd.HasFlag("--no-auto-ini");

        FallbackScanFile[] fallbacks = string.IsNullOrWhiteSpace(blrIniPath)
            ? []
            : [new FallbackScanFile(BlrConstants.BlrIniRelativePath, blrIniPath.Trim())];

        Dictionary<string, string>? overrides = enforceIni
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [BlrConstants.BlrIniRelativePath] = BlrConstants.InstallModeEnforce
            }
            : null;

        return new LiveScanOptions
        {
            FallbackFiles = fallbacks,
            InstallModeOverrides = overrides,
            AutoIncludeProxyBlrIni = !noAutoIni
        };
    }

    private static OwnedHttpClientScope CreateHttpClientScope(HttpClient? injectedHttpClient)
    {
        if (injectedHttpClient is not null)
        {
            return new OwnedHttpClientScope(injectedHttpClient, ownsClient: false);
        }

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(15)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BlrConstants.UserAgent);
        return new OwnedHttpClientScope(client, ownsClient: true);
    }

    private static void WriteTextFileAtomically(string fullPath, string content)
    {
        string? parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string tempPath = $"{fullPath}.{Guid.NewGuid():N}.partial";
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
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
                    // Best-effort cleanup of temp output file.
                }
            }
        }
    }

    private static Task PrintUsageAsync(TextWriter stdout)
    {
        string usage =
            $"""
            BlrClientUpdate.Cli ({BlrConstants.ProgramVersion}) - BLR v1.40 Client Update Publisher CLI

            Usage:
              blr-cu keygen [--out <path>] [--force]
              blr-cu pubkey [--key <path>]
              blr-cu add-server <name> <admin-url> --token <token> [--default]
              blr-cu scan --live <patches-live-dir> [--blr-ini <path>] [--enforce-ini] [--no-auto-ini]
              blr-cu build-envelope --live <patches-live-dir> --version <v140-build-vMAJOR.MINOR.PATCH> --out <envelope.json> [--notes "..."] [--key <path>] [--enforce-ini]
              blr-cu push --live <patches-live-dir> [--version <v140-build-vMAJOR.MINOR.PATCH>] [--notes "..."] [--server <url-or-name>] [--token <token>] [--key <path>] [--no-activate] [--enforce-ini]
              blr-cu mod-push (--folder <baked map folder> | --zip <file>) --id <id> --name <name> --version <version> --author <player name> [--description "..."] (--check | --key <map key file> [--out <file>])
              blr-cu status [--server <url-or-name>] [--token <token>]
              blr-cu activate <v140-build-vMAJOR.MINOR.PATCH> [--server <url-or-name>] [--token <token>]

            Environment:
              BLR_CU_HOME      Operator config directory (default: ~/.blr-client-update)
              BLR_CU_KEY_PATH  Default Ed25519 publisher key file (default: <Home>/publisher-key.json)
              BLR_CU_TOKEN     Admin API bearer token override
              BLR_CU_SERVER    Admin API server URL or saved profile override
              BLR_CU_MAP_KEY_PATH  mod-push: key file that signs maps. It is not the publisher key
              BLR_CU_R2_URL    mod-push: https://<account id>.r2.cloudflarestorage.com/<bucket>
              BLR_CU_R2_KEY_ID, BLR_CU_R2_SECRET  mod-push: R2 API token with write access to the bucket
            """;

        return stdout.WriteLineAsync(usage);
    }

    private readonly struct OwnedHttpClientScope(HttpClient client, bool ownsClient) : IDisposable
    {
        public HttpClient Client { get; } = client;

        public void Dispose()
        {
            if (ownsClient)
            {
                Client.Dispose();
            }
        }
    }
}
