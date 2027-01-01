using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>What an install, resume or repair has to do.</summary>
/// <param name="Downloads">Files that are missing or broken.</param>
/// <param name="LeftAlone">Files that differ from the stock game but can come from a client update. They are not touched.</param>
public sealed record GameInstallPlan(GameInstallList List, IReadOnlyList<GameFileEntry> Downloads, IReadOnlyList<string> LeftAlone)
{
    public long DownloadBytes => Downloads.Sum(static f => f.PackedSize);
}

public enum GameInstallStage
{
    Checking,
    Downloading
}

public sealed record GameInstallProgress(GameInstallStage Stage, long DoneBytes, long TotalBytes, int DoneFiles, int TotalFiles, string CurrentPath)
{
    public double Fraction => TotalBytes > 0 ? Math.Clamp((double)DoneBytes / TotalBytes, 0, 1) : 1;
}

/// <summary>
/// Installs and repairs the full v1.40 game from a signed file list. It is separate from <see cref="ClientPatchService"/>,
/// which still refuses <c>BLR.exe</c>. Cancelling is how a download is paused: the next run continues where it stopped.
/// </summary>
public sealed class GameInstallService : IDisposable
{
    private const int MaxListBytes = 16 * 1024 * 1024;
    private const int BufferBytes = 128 * 1024;
    private const int ParallelDownloads = 4;
    private const int MaxFailuresWithoutProgress = 8;
    private const int MaxBrokenDownloads = 3;
    private const long SpareDiskBytes = 256L * 1024 * 1024;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly GameInstallOptions _options;
    private readonly string _publicKey;
    private readonly StockExePin _stockExe;
    private readonly TimeSpan _retryDelay;
    private readonly TimeSpan _stallTimeout;
    private readonly HttpClient _http;

    public GameInstallService(
        GameInstallOptions options,
        string publicKey,
        StockExePin? stockExe = null,
        TimeSpan? retryDelay = null,
        TimeSpan? stallTimeout = null)
    {
        _options = options;
        _publicKey = publicKey;
        _stockExe = stockExe ?? StockExePin.Default;
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(1);
        _stallTimeout = stallTimeout ?? TimeSpan.FromSeconds(60);

        // Unlike client updates, this follows redirects: the Internet Archive answers every download with one.
        // .NET never follows a redirect from https to http, and every file is checked against the signed list.
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(BlrConstants.UserAgent);
    }

    public void Dispose() => _http.Dispose();

    /// <summary>Downloads the file list and checks its signature.</summary>
    public async Task<GameInstallList> GetListAsync(CancellationToken ct = default)
    {
        EnsureAvailable();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_stallTimeout);
        try
        {
            using HttpResponseMessage response = await _http
                .GetAsync(ParseAddress(_options.ListUrl), HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(MaxListBytes, timeout.Token).ConfigureAwait(false);
            string json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return SignedGameInstallList.Verify(json, _publicKey, _stockExe);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new ClientUpdateException("The game file list could not be downloaded. Check your connection and try again.", ex);
        }
    }

    /// <summary>
    /// Compares the folder with the list. Changes nothing except the installer's own log of checked files.
    /// </summary>
    /// <param name="updateFiles">
    /// Paths of the current client update, or <see langword="null"/> when unknown. Updates may replace stock DLC files, and
    /// a repair must not undo that.
    /// </param>
    public async Task<GameInstallPlan> PlanAsync(
        string root,
        GameInstallList list,
        IReadOnlySet<string>? updateFiles,
        IProgress<GameInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        EnsureAvailable();
        GameInstallRules.Validate(list, _stockExe);
        var folder = new GameInstallFolder(root);
        bool unfinished = GameInstallFolder.Examine(folder.Root) == GameFolderState.Unfinished;
        Func<GameFileEntry, FileInfo, bool> isDone = folder.ReadDone();
        bool isNewInstall = folder.IsNewInstall;

        var downloads = new List<GameFileEntry>();
        var leftAlone = new List<string>();
        var meter = new Meter(progress, GameInstallStage.Checking, list.Files.Sum(static f => f.Size), list.Files.Count);
        foreach (GameFileEntry file in list.Files)
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(AllowlistRules.ResolveInsideRoot(folder.Root, file.Path));
            if (!info.Exists)
            {
                downloads.Add(file);
            }
            else if (file.InstallMode != BlrConstants.InstallModeIfMissing && !(unfinished && isDone(file, info)))
            {
                if (info.Length == file.Size && await HashFileAsync(info.FullName, ct).ConfigureAwait(false) == file.Sha256)
                {
                    if (unfinished)
                    {
                        folder.MarkDone(file, info.FullName);
                    }
                }
                else if (!isNewInstall && AllowlistRules.IsAllowedManifestPath(file.Path) && updateFiles?.Contains(file.Path) != false)
                {
                    leftAlone.Add(file.Path);
                }
                else
                {
                    downloads.Add(file);
                }
            }

            meter.Add(file.Size, file.Path);
            meter.FileDone(file.Path);
        }

        return new GameInstallPlan(list, downloads, leftAlone);
    }

    /// <summary>
    /// Downloads the files of <paramref name="plan"/>, checks each one and only then moves it into place. <c>BLR.exe</c>
    /// comes last, so a folder with an unfinished install never looks like a complete game.
    /// </summary>
    public async Task InstallAsync(string root, GameInstallPlan plan, IProgress<GameInstallProgress>? progress = null, CancellationToken ct = default)
    {
        EnsureAvailable();
        GameInstallRules.Validate(plan.List, _stockExe);
        Uri[] sources = [.. _options.FileUrls.Select(static url => ParseAddress(url.TrimEnd('/') + "/"))];
        var folder = new GameInstallFolder(root);
        try
        {
            foreach (GameFileEntry file in plan.Downloads)
            {
                EnsureNotInUse(AllowlistRules.ResolveInsideRoot(folder.Root, file.Path), file.Path);
            }

            folder.Begin();
            EnsureDiskSpace(folder, plan);

            var meter = new Meter(progress, GameInstallStage.Downloading, plan.DownloadBytes, plan.Downloads.Count);
            meter.Add(plan.Downloads.Sum(folder.GetPartLength), string.Empty);

            await Parallel.ForEachAsync(
                plan.Downloads.Where(f => f.Path != _stockExe.Path),
                new ParallelOptions { MaxDegreeOfParallelism = ParallelDownloads, CancellationToken = ct },
                async (file, token) => await InstallFileAsync(folder, file, sources, meter, token).ConfigureAwait(false)).ConfigureAwait(false);
            if (plan.Downloads.FirstOrDefault(f => f.Path == _stockExe.Path) is { } exe)
            {
                await InstallFileAsync(folder, exe, sources, meter, ct).ConfigureAwait(false);
            }

            await StockExeVerifier.VerifyStockExeAsync(folder.Root, _stockExe.Size, _stockExe.Sha256, ct).ConfigureAwait(false);
            folder.Finish();
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new ClientUpdateException($"Windows does not let the launcher write to '{folder.Root}'. Choose another folder, outside Program Files.", ex);
        }
        catch (IOException ex)
        {
            throw new ClientUpdateException($"The game could not be written to disk: {ex.Message}", ex);
        }
    }

    private async Task InstallFileAsync(GameInstallFolder folder, GameFileEntry file, Uri[] sources, Meter meter, CancellationToken ct)
    {
        string target = AllowlistRules.ResolveInsideRoot(folder.Root, file.Path);
        string part = folder.GetPartPath(file);
        string unpacked = Path.ChangeExtension(part, ".unpacked");
        int source = 0;
        for (int broken = 0; ;)
        {
            source = await DownloadAsync(file, part, sources, source, meter, ct).ConfigureAwait(false);
            string ready = file.Packing == GameInstallRules.PackingDeflate ? unpacked : part;
            if (await CheckAsync(file, part, ready, ct).ConfigureAwait(false))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                EnsureNotInUse(target, file.Path);
                File.Move(ready, target, overwrite: true);
                File.Delete(part);
                folder.MarkDone(file, target);
                meter.FileDone(file.Path);
                return;
            }

            File.Delete(part);
            File.Delete(unpacked);
            meter.Add(-file.PackedSize, file.Path);
            if (++broken == Math.Max(MaxBrokenDownloads, sources.Length))
            {
                throw new ClientUpdateException($"'{file.Path}' arrived damaged {broken} times. Try again later.");
            }

            source = (source + 1) % sources.Length;
        }
    }

    /// <summary>Unpacks the download if needed and compares it with the signed size and SHA-256.</summary>
    private static async Task<bool> CheckAsync(GameFileEntry file, string part, string ready, CancellationToken ct)
    {
        if (ready == part)
        {
            return await HashFileAsync(part, ct).ConfigureAwait(false) == file.Sha256;
        }

        try
        {
            await using var packed = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true);
            await using var inflated = new DeflateStream(packed, CompressionMode.Decompress);
            await using var output = new FileStream(ready, FileMode.Create, FileAccess.Write, FileShare.None, BufferBytes, useAsync: true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[BufferBytes];
            long size = 0;
            int read;
            while ((read = await inflated.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if ((size += read) > file.Size)
                {
                    return false;
                }

                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }

            return size == file.Size && Convert.ToHexStringLower(hash.GetHashAndReset()) == file.Sha256;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// Brings <paramref name="part"/> to its full length, from where it stopped. Returns the source that delivered the end.
    /// </summary>
    private async Task<int> DownloadAsync(GameFileEntry file, string part, Uri[] sources, int source, Meter meter, CancellationToken ct)
    {
        await using var output = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, BufferBytes, useAsync: true);
        if (output.Length > file.PackedSize)
        {
            output.SetLength(0);
            meter.Add(-file.PackedSize, file.Path);
        }

        int failures = 0;
        var refused = new HashSet<int>();
        while (output.Length < file.PackedSize)
        {
            long before = output.Length;
            if (await TryDownloadAsync(file, output, sources[source], meter, ct).ConfigureAwait(false) is not { } failure)
            {
                break;
            }

            if (failure.IsFinal)
            {
                refused.Add(source);
            }

            failures = output.Length > before ? 1 : failures + 1;
            if (refused.Count == sources.Length || failures > MaxFailuresWithoutProgress)
            {
                throw new ClientUpdateException($"'{file.Path}' could not be downloaded: {failure.Problem}. Your progress is kept.");
            }

            do
            {
                source = (source + 1) % sources.Length;
            }
            while (refused.Contains(source));

            TimeSpan wait = _retryDelay * Math.Pow(2, failures - 1);
            wait = failure.RetryAfter > wait ? failure.RetryAfter : wait;
            await Task.Delay(wait < MaxRetryDelay ? wait : MaxRetryDelay, ct).ConfigureAwait(false);
        }

        return source;
    }

    /// <param name="IsFinal">Whether asking this source for the same file again is pointless.</param>
    private sealed record Failure(string Problem, bool IsFinal = false, TimeSpan RetryAfter = default);

    /// <summary>One request for the rest of the file. Returns <see langword="null"/> when the file is complete.</summary>
    private async Task<Failure?> TryDownloadAsync(GameFileEntry file, FileStream output, Uri source, Meter meter, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(_stallTimeout);
        try
        {
            long have = output.Length;
            using var request = new HttpRequestMessage(HttpMethod.Get, GetAddress(source, file));
            request.Headers.Range = new RangeHeaderValue(file.Offset + have, file.Offset + file.PackedSize - 1);
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);

            int status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.OK && file.Offset == 0 && response.Content.Headers.ContentLength == file.PackedSize)
            {
                // This server can't resume, but it sends exactly this file, so start the file again.
                output.SetLength(0);
                meter.Add(-have, file.Path);
            }
            else if (response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From == file.Offset + have)
            {
                output.Position = have;
            }
            else if (status is >= 500 or 408 or 429)
            {
                return new Failure($"the server answered {status}", RetryAfter: response.Headers.RetryAfter?.Delta ?? TimeSpan.Zero);
            }
            else
            {
                return new Failure(response.IsSuccessStatusCode ? "the server does not support partial downloads" : $"the server answered {status}", IsFinal: true);
            }

            await CopyAsync(response, output, file, meter, stall).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException)
        {
            return new Failure(ex.Message.TrimEnd('.'));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Failure("the server stopped answering");
        }
    }

    private async Task CopyAsync(HttpResponseMessage response, FileStream output, GameFileEntry file, Meter meter, CancellationTokenSource stall)
    {
        await using Stream input = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        var buffer = new byte[BufferBytes];
        while (output.Position < file.PackedSize)
        {
            stall.CancelAfter(_stallTimeout);
            int wanted = (int)Math.Min(buffer.Length, file.PackedSize - output.Position);
            int read;
            try
            {
                read = await input.ReadAsync(buffer.AsMemory(0, wanted), stall.Token).ConfigureAwait(false);
            }
            catch (IOException ex) when (ex is not HttpIOException)
            {
                // A lost connection. Keep it apart from disk errors, which are IOExceptions too.
                throw new HttpRequestException(ex.Message, ex);
            }

            if (read == 0)
            {
                throw new HttpRequestException("the connection was closed early");
            }

            // Not cancellable, so a pause never leaves half a block behind.
            await output.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None).ConfigureAwait(false);
            meter.Add(read, file.Path);
        }

        await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private void EnsureAvailable()
    {
        if (!_options.IsAvailable)
        {
            throw new InvalidOperationException("The game installer is switched off.");
        }
    }

    private static Uri ParseAddress(string address)
        => Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            ? uri
            : throw new ClientUpdateException($"'{address}' is not an https address.");

    private static Uri GetAddress(Uri source, GameFileEntry file)
        => new(source.AbsoluteUri + string.Join('/', file.Source.Split('/').Select(Uri.EscapeDataString)));

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
        => await Sha256Helper.ComputeFileHexAsync(path, ct).ConfigureAwait(false);

    private static void EnsureNotInUse(string fullPath, string path)
    {
        if (!File.Exists(fullPath))
        {
            return;
        }

        try
        {
            using var probe = new FileStream(fullPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LockedFileException(path, $"{path} is in use or read-only. Close Blacklight: Retribution and try again.", ex);
        }
    }

    private static void EnsureDiskSpace(GameInstallFolder folder, GameInstallPlan plan)
    {
        // Finished files, plus the packed copies that exist at the same time while files are unpacked.
        long needed = plan.Downloads.Sum(static f => f.Size) - plan.Downloads.Where(static f => f.Packing == GameInstallRules.PackingNone).Sum(folder.GetPartLength)
                      + plan.Downloads.Where(static f => f.Packing == GameInstallRules.PackingDeflate).Select(static f => f.PackedSize)
                          .OrderDescending().Take(ParallelDownloads).Sum()
                      + SpareDiskBytes;
        long free;
        try
        {
            free = new DriveInfo(folder.Root).AvailableFreeSpace;
        }
        catch (ArgumentException)
        {
            return; // A network folder. Windows reports a full disk while writing.
        }

        if (plan.Downloads.Count > 0 && free < needed)
        {
            throw new ClientUpdateException(
                $"Not enough space: this needs {FileSizeFormatter.FormatBytes(needed)}, and the drive has {FileSizeFormatter.FormatBytes(free)} free.");
        }
    }

    /// <summary>Adds up progress from parallel downloads and reports it about five times a second.</summary>
    private sealed class Meter(IProgress<GameInstallProgress>? progress, GameInstallStage stage, long totalBytes, int totalFiles)
    {
        private readonly object _gate = new();
        private long _bytes;
        private int _files;
        private long _lastReport = long.MinValue;

        public void Add(long bytes, string path) => Update(bytes, 0, path);

        public void FileDone(string path) => Update(0, 1, path);

        private void Update(long bytes, int files, string path)
        {
            lock (_gate)
            {
                _bytes += bytes;
                _files += files;
                long now = Environment.TickCount64;
                if (progress is not null && (now - 200 >= _lastReport || _files == totalFiles))
                {
                    _lastReport = now;
                    progress.Report(new GameInstallProgress(stage, _bytes, totalBytes, _files, totalFiles, path));
                }
            }
        }
    }
}
