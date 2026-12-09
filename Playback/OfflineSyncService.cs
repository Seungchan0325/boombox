using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Storage;

namespace Boombox.Playback;

/// <summary>The track list couldn't be read completely, or is empty, so it must not be saved or synced.</summary>
public sealed class IncompleteCollectionException() : Exception("The track list could not be read completely.");

/// <summary>
/// Downloads queued offline tracks (two at a time) and keeps saved playlists in sync. Runs only
/// while signed in: <see cref="Start"/> after sign-in, <see cref="Stop"/> when the session ends.
/// </summary>
/// <remarks>
/// Syncing deletes downloads, so it only applies a track list that is certainly complete: every
/// page was read, every entry was understood, it isn't empty (the parser returns an empty list for
/// a response it doesn't understand), and the account is the one that saved it, before and after
/// loading. Even then the server may have left tracks out, which the repository's grace period covers.
/// </remarks>
public sealed partial class OfflineSyncService : IOfflineSyncService, IDisposable
{
    public const int MaxConcurrentDownloads = 2;
    public const int MaxAttempts = 3;
    private const int MaxPages = 500;

    private sealed partial class Run : IDisposable
    {
        public CancellationTokenSource Cts { get; } = new();
        public bool IsReady;
        public bool IsWaitingForNetwork;
        public int ActiveWorkers;
        public int QueueVersion;

        public void Dispose() => Cts.Cancel();
    }

    private readonly OfflineRepository _repository;
    private readonly OfflineDownloader _downloader;
    private readonly IInnerTubeClient _innerTube;
    private readonly Func<string?> _dataSyncId;
    private readonly Func<AppSettings> _settings;
    private readonly Func<string?, Track?, Task>? _saveExtras;
    private readonly TimeSpan _retryDelay;
    private readonly TimeSpan _networkRetryDelay;
    private readonly TimeSpan _startupSyncDelay;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly Lock _gate = new();

    private Run? _run;
    private bool _reconciled;

    /// <summary>Data saver is on: background playlist sync waits (set by DataSaverMonitor).</summary>
    public Func<bool>? IsDataSaverActive { get; set; }

    /// <param name="saveExtras">Saves artwork (by URL) and lyrics (for a track); failures are ignored.</param>
    public OfflineSyncService(
        OfflineRepository repository,
        OfflineDownloader downloader,
        IInnerTubeClient innerTube,
        Func<string?> dataSyncId,
        Func<AppSettings> settings,
        Func<string?, Track?, Task>? saveExtras = null,
        TimeSpan? retryDelay = null,
        TimeSpan? networkRetryDelay = null,
        TimeSpan? startupSyncDelay = null)
    {
        _repository = repository;
        _downloader = downloader;
        _innerTube = innerTube;
        _dataSyncId = dataSyncId;
        _settings = settings;
        _saveExtras = saveExtras;
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(5);
        _networkRetryDelay = networkRetryDelay ?? TimeSpan.FromMinutes(1);
        _startupSyncDelay = startupSyncDelay ?? TimeSpan.FromSeconds(15);

        _repository.WorkQueued += OnWorkQueued;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    public void Start()
    {
        Run run;
        lock (_gate)
        {
            if (_run is not null)
            {
                return;
            }

            _run = run = new Run();
        }

        var token = run.Cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                lock (_gate)
                {
                    // Once per process: it deletes temp files, which later runs may be writing.
                    if (!_reconciled)
                    {
                        _reconciled = true;
                        _repository.Reconcile();
                    }

                    run.IsReady = true;
                }

                Pump();

                // Don't compete with the first screen for bandwidth.
                await Task.Delay(_startupSyncDelay, token).ConfigureAwait(false);
                await AutoSyncAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Signed out.
            }
            catch (Exception ex)
            {
                DiagLog.Write("Offline", $"Startup failed: {ex.Message}");
            }
        });
    }

    /// <summary>Stops downloading. Interrupted tracks go back to the queue.</summary>
    public void Stop()
    {
        Run? run;
        lock (_gate)
        {
            run = _run;
            _run = null;
        }

        run?.Dispose();
    }

    public void Dispose()
    {
        _repository.WorkQueued -= OnWorkQueued;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        Stop();
    }

    // ── Saving ──────────────────────────────────────────────────────────────────

    /// <summary>Reads every page of an album or playlist. Throws if the list may be incomplete.</summary>
    public async Task<OfflineCollectionSnapshot> LoadCollectionAsync(string browseId, CancellationToken cancellationToken = default)
    {
        browseId = NormalizeBrowseId(browseId);
        var accountKey = GetAccountKey();
        var detail = await _innerTube
            .GetCollectionDetailAsync(browseId, bypassCache: true, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var tracks = new List<Track>(detail.Tracks);
        var skipped = detail.SkippedItemCount;
        var continuation = detail.ContinuationToken;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (!string.IsNullOrWhiteSpace(continuation))
        {
            if (!seen.Add(continuation) || seen.Count > MaxPages)
            {
                throw new IncompleteCollectionException();
            }

            var page = await _innerTube
                .GetCollectionDetailAsync(browseId, continuation, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (page.Tracks.Count == 0)
            {
                throw new IncompleteCollectionException();
            }

            tracks.AddRange(page.Tracks);
            skipped += page.SkippedItemCount;
            continuation = page.ContinuationToken;
        }

        // Some album pages only list their tracks through the album's playlist.
        if (tracks.Count == 0 && detail.IsAlbum && !string.IsNullOrWhiteSpace(detail.PlaylistId))
        {
            tracks.AddRange(await _innerTube
                .GetQueueTracksAsync(detail.PlaylistId, cancellationToken: cancellationToken)
                .ConfigureAwait(false));
        }

        if (tracks.Count == 0 || !string.Equals(accountKey, GetAccountKey(), StringComparison.Ordinal))
        {
            throw new IncompleteCollectionException();
        }

        return new OfflineCollectionSnapshot(
            new OfflineCollection(browseId, detail.Title, detail.ThumbnailUrl, AutoSync: !detail.IsAlbum, accountKey),
            tracks,
            skipped);
    }

    public async Task SaveCollectionAsync(OfflineCollectionSnapshot snapshot)
    {
        await Task.Run(() => _repository.SaveCollection(snapshot.Collection, snapshot.Tracks)).ConfigureAwait(false);
        await SaveExtrasAsync(snapshot.Collection.ThumbnailUrl, track: null).ConfigureAwait(false);
    }

    public Task RemoveCollectionAsync(string browseId)
        => Task.Run(() => _repository.RemoveCollection(NormalizeBrowseId(browseId)));

    public Task PinTrackAsync(Track track) => Task.Run(() => _repository.PinTrack(track));

    public Task UnpinTrackAsync(string videoId) => Task.Run(() => _repository.UnpinTrack(videoId));

    public Task RetryFailedAsync() => Task.Run(_repository.RetryFailed);

    /// <summary>"PL…" and "LM" become the page ids ("VLPL…", "VLLM") collections are stored under.</summary>
    public static string NormalizeBrowseId(string id)
        => id.StartsWith("VL", StringComparison.Ordinal) || id.StartsWith("MPREb_", StringComparison.Ordinal) ? id : $"VL{id}";

    // ── Playlist sync ───────────────────────────────────────────────────────────

    private async Task AutoSyncAsync(CancellationToken cancellationToken)
    {
        if (IsDataSaverActive?.Invoke() == true)
        {
            DiagLog.Write("Offline", "Auto-sync skipped: data saver is on");
            return;
        }

        if (_settings().EnableOfflinePlaylistAutoSync)
        {
            await SyncOfflinePlaylistsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<OfflineSyncResult> SyncOfflinePlaylistsAsync(CancellationToken cancellationToken = default)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int synced = 0, skipped = 0, failed = 0;
            var collections = await Task.Run(_repository.GetCollections, cancellationToken).ConfigureAwait(false);
            foreach (var collection in collections.Where(static c => c.AutoSync))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (collection.AccountKey is null ||
                    !string.Equals(collection.AccountKey, GetAccountKey(), StringComparison.Ordinal))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    var latest = await LoadCollectionAsync(collection.BrowseId, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(latest.Collection.AccountKey, collection.AccountKey, StringComparison.Ordinal))
                    {
                        skipped++;
                        continue;
                    }

                    if (latest.SkippedItemCount > 0)
                    {
                        DiagLog.Write("Offline", $"{latest.SkippedItemCount} entries of {collection.BrowseId} couldn't be read");
                        throw new IncompleteCollectionException();
                    }

                    var title = string.IsNullOrWhiteSpace(latest.Collection.Title) ? collection.Title : latest.Collection.Title;
                    _repository.UpdateCollection(
                        collection.BrowseId,
                        title,
                        latest.Collection.ThumbnailUrl ?? collection.ThumbnailUrl,
                        latest.Tracks);
                    synced++;
                    await SaveExtrasAsync(latest.Collection.ThumbnailUrl, track: null).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    failed++;
                    DiagLog.Write("Offline", $"Sync kept {collection.BrowseId} unchanged: {ex.Message}");
                }
            }

            DiagLog.Write("Offline", $"Sync finished: {synced} synced, {skipped} other account, {failed} failed");
            return new OfflineSyncResult(synced, skipped, failed);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    /// <summary>A hash of the signed-in account's id, or null when it isn't known.</summary>
    private string? GetAccountKey()
        => _dataSyncId() is { Length: > 0 } id
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))
            : null;

    // ── Downloads ───────────────────────────────────────────────────────────────

    private void OnWorkQueued(object? sender, EventArgs e) => Pump();

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        Run? run;
        lock (_gate)
        {
            run = _run;
        }

        if (!e.IsAvailable || run is null)
        {
            return;
        }

        ResumeAfterNetworkError(run);
        AutoSyncInBackground(run);
    }

    /// <summary>Runs the background playlist sync now (data saver was turned off).</summary>
    public void ResumeAutoSync()
    {
        Run? run;
        lock (_gate)
        {
            run = _run;
        }

        if (run is { IsReady: true })
        {
            AutoSyncInBackground(run);
        }
    }

    private void AutoSyncInBackground(Run run)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await AutoSyncAsync(run.Cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Signed out.
            }
            catch (Exception ex)
            {
                DiagLog.Write("Offline", $"Sync failed: {ex.Message}");
            }
        });
    }

    private void Pump()
    {
        lock (_gate)
        {
            if (_run is not { IsReady: true } run)
            {
                return;
            }

            // Tells a worker that's about to exit to look at the queue once more.
            run.QueueVersion++;
            while (!run.IsWaitingForNetwork && run.ActiveWorkers < MaxConcurrentDownloads)
            {
                run.ActiveWorkers++;
                _ = Task.Run(() => WorkAsync(run));
            }
        }
    }

    private async Task WorkAsync(Run run)
    {
        var token = run.Cts.Token;
        while (true)
        {
            int version;
            lock (_gate)
            {
                version = run.QueueVersion;
            }

            OfflineDownloadJob? job = null;
            try
            {
                if (!token.IsCancellationRequested && !run.IsWaitingForNetwork)
                {
                    job = _repository.TakeNext();
                }
            }
            catch (Exception ex)
            {
                DiagLog.Write("Offline", $"Could not read the download queue: {ex.Message}");
            }

            if (job is null)
            {
                lock (_gate)
                {
                    if (version == run.QueueVersion || token.IsCancellationRequested || run.IsWaitingForNetwork)
                    {
                        run.ActiveWorkers--;
                        return;
                    }
                }

                continue;
            }

            try
            {
                await ProcessAsync(run, job, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The result couldn't be recorded (e.g. the disk is full). The track stays marked
                // as downloading, so it isn't retried in a tight loop; the next start resumes it.
                DiagLog.Write("Offline", $"Could not record {job.Track.VideoId}: {ex.Message}");
            }
        }
    }

    private async Task ProcessAsync(Run run, OfflineDownloadJob job, CancellationToken token)
    {
        var videoId = job.Track.VideoId;
        try
        {
            var (stream, tempPath) = await _downloader
                .DownloadAsync(videoId, _settings().OfflineQuality, refreshToken: job.Attempts > 0, token)
                .ConfigureAwait(false);
            try
            {
                if (!_repository.Complete(videoId, stream, tempPath))
                {
                    return;
                }
            }
            finally
            {
                OfflineDownloader.TryDelete(tempPath);
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            _repository.Requeue(videoId);
            return;
        }
        catch (Exception ex) when (IsConnectionProblem(ex))
        {
            DiagLog.Write("Offline", $"Waiting for the network: {ex.Message}");
            WaitForNetwork(run);
            _repository.Requeue(videoId);
            return;
        }
        catch (Exception ex)
        {
            DiagLog.Write("Offline", $"Attempt {job.Attempts + 1} failed for {videoId}: {ex.Message}");
            _repository.ReportFailure(videoId, ex.Message, MaxAttempts);
            try
            {
                await Task.Delay(_retryDelay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Signed out; the worker loop exits.
            }

            return;
        }

        await SaveExtrasAsync(job.Track.ThumbnailUrl, job.Track).ConfigureAwait(false);
    }

    /// <summary>
    /// Problems that would hit every track (offline, timeout, server trouble, expired session).
    /// They pause the queue instead of using up a track's attempts.
    /// </summary>
    private static bool IsConnectionProblem(Exception ex) => ex switch
    {
        OperationCanceledException => true, // Not our cancellation, so an HTTP timeout.
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests } => true,
        HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError } => true,
        _ => false
    };

    private void WaitForNetwork(Run run)
    {
        lock (_gate)
        {
            if (run.IsWaitingForNetwork)
            {
                return;
            }

            run.IsWaitingForNetwork = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_networkRetryDelay, run.Cts.Token).ConfigureAwait(false);
                ResumeAfterNetworkError(run);
            }
            catch (OperationCanceledException)
            {
                // Signed out.
            }
        });
    }

    private void ResumeAfterNetworkError(Run run)
    {
        lock (_gate)
        {
            run.IsWaitingForNetwork = false;
        }

        Pump();
    }

    private async Task SaveExtrasAsync(string? artworkUrl, Track? track)
    {
        if (_saveExtras is null)
        {
            return;
        }

        try
        {
            await _saveExtras(artworkUrl, track).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagLog.Write("Offline", $"Could not save artwork or lyrics: {ex.Message}");
        }
    }
}
