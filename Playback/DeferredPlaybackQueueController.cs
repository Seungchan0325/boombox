using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Storage;

namespace Boombox.Playback;

/// <summary>
/// Coordinates playback queue, Shuffle/Repeat, 15s pre-track gapless prefetching,
/// /next auto-radio continuation, and debounced SQLite playback state persistence.
/// </summary>
public sealed partial class DeferredPlaybackQueueController : IQueueService, IDisposable
{
    private static readonly TimeSpan PrefetchLeadTime = TimeSpan.FromSeconds(18);

    private readonly AudioPlaybackEngine _engine;
    private readonly IInnerTubeClient _innerTube;
    private readonly PlaybackStateRepository _stateRepo;
    private readonly QueueOrderState _state = new();
    private readonly Lock _stateGate = new();
    private readonly Timer _saveDebounceTimer;

    // Serializes SQLite writes from the debounce timer, explicit saves and Dispose.
    private readonly Lock _saveGate = new();

    private string? _automixPlaylistId;
    private string? _automixParams;

    // Radio of the album or playlist the queue came from. Used only once the queue has ended, so
    // (unlike _automixPlaylistId) it never adds tracks to an album that is still playing or repeating.
    private string? _collectionRadioId;
    private string? _queueSourceTitle;
    private IReadOnlyList<QueueChip> _queueChips = [];
    private volatile bool _autoplayEnabled = true;

    // Continuation of the radio playlist panel. Re-requesting /next with the same seed returns
    // the same first page (all duplicates); the continuation fetches the following tracks.
    private string? _radioContinuation;
    private string? _radioContinuationPlaylistId;
    private string? _lastPrefetchedVideoId;
    private int _radioExtensionInFlight;

    // Bumped whenever the queue is replaced or cleared, so radio results requested for an
    // earlier queue are dropped instead of being appended to the new one. Guarded by _stateGate.
    private int _queueGeneration;

    // The rest of a long album/playlist still being fetched for the current queue (see
    // SetQueueAsync's loadRemaining). Reaching the queue's end waits for it. Guarded by _stateGate.
    private (Task Load, int Generation)? _pendingCollectionRest;

    // Cancels that load's page requests once another queue replaces the one it belongs to.
    // Guarded by _stateGate.
    private CancellationTokenSource? _collectionRestCts;

    // Nothing may be written to playback_state until the persisted state has been loaded:
    // before that the in-memory queue is empty, and saving it would wipe the user's queue
    // (e.g. closing the window on the sign-in screen).
    private volatile bool _stateRestored;
    private readonly TaskCompletionSource _stateRestoredTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task StateRestored => _stateRestoredTcs.Task;
    private volatile bool _disposed;
    private int _restoreStarted;

    // The track the queue moved onto by itself (track ended, Next, gapless roll-over, a skip). Only such a
    // track is skipped when it can't be played; one the user picked stays, with the reason shown.
    // Guarded by _stateGate, like the skip count.
    private string? _autoAdvancedVideoId;
    private int _consecutiveSkips;

    /// <summary>The next song is being made ready for gapless playback (raised off the UI thread).</summary>
    public event EventHandler<Track>? NextTrackPrefetching;

    public DeferredPlaybackQueueController(
        AudioPlaybackEngine engine,
        IInnerTubeClient innerTube,
        PlaybackStateRepository stateRepo)
    {
        _engine = engine;
        _innerTube = innerTube;
        _stateRepo = stateRepo;

        _saveDebounceTimer = new Timer(_ => SavePersistedStateSync(), null, Timeout.Infinite, Timeout.Infinite);
        _engine.TrackEnded += OnEngineTrackEnded;
        _engine.TrackAdvanced += OnEngineTrackAdvanced;
        _engine.SnapshotChanged += OnEngineSnapshotChanged;
        _engine.FailedTrackSkipRequested += OnEngineFailedTrackSkipRequested;
        _engine.FailureActionProvider = DecideFailureAction;
    }

    public IReadOnlyList<Track> Items
    {
        get
        {
            lock (_stateGate)
            {
                return _state.Items.ToArray();
            }
        }
    }

    public int CurrentIndex
    {
        get
        {
            lock (_stateGate)
            {
                return _state.CurrentIndex;
            }
        }
    }

    public Track? CurrentTrack
    {
        get
        {
            lock (_stateGate)
            {
                return _state.CurrentTrack;
            }
        }
    }

    public Track? NextTrack
    {
        get
        {
            lock (_stateGate)
            {
                return _state.NextTrack;
            }
        }
    }

    public bool IsShuffleEnabled
    {
        get
        {
            lock (_stateGate)
            {
                return _state.IsShuffleEnabled;
            }
        }
    }

    public RepeatMode RepeatMode
    {
        get
        {
            lock (_stateGate)
            {
                return _state.RepeatMode;
            }
        }
    }

    public bool CanGoPrevious
    {
        get
        {
            lock (_stateGate)
            {
                return _state.CanGoPrevious;
            }
        }
    }

    public bool CanGoNext
    {
        get
        {
            lock (_stateGate)
            {
                return _state.CanGoNext;
            }
        }
    }

    public event EventHandler? QueueChanged;

    public bool IsAutoplayEnabled
    {
        get => _autoplayEnabled;
        set => _autoplayEnabled = value;
    }

    public string? QueueSourceTitle
    {
        get
        {
            lock (_stateGate)
            {
                return _queueSourceTitle;
            }
        }
    }

    public IReadOnlyList<QueueChip> QueueChips
    {
        get
        {
            lock (_stateGate)
            {
                return _queueChips;
            }
        }
    }

    public void SetQueueSource(string? title)
    {
        lock (_stateGate)
        {
            _queueSourceTitle = string.IsNullOrWhiteSpace(title) ? null : title;
        }

        NotifyQueueUpdated();
    }

    public async Task ApplyQueueChipAsync(QueueChip chip, CancellationToken cancellationToken = default)
    {
        string? seed;
        int generation;
        lock (_stateGate)
        {
            seed = _state.CurrentTrack?.VideoId;
            generation = _queueGeneration;
        }

        if (seed is null || string.IsNullOrWhiteSpace(chip.PlaylistId))
        {
            return;
        }

        var result = await _innerTube.GetWatchNextQueueAsync(seed, chip.PlaylistId, chip.Params, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (result.Tracks.Count <= 1 && !string.IsNullOrWhiteSpace(result.ContinuationToken))
        {
            var more = await _innerTube.GetWatchNextQueueAsync(seed, chip.PlaylistId, chip.Params, result.ContinuationToken, cancellationToken)
                .ConfigureAwait(false);
            result = result with
            {
                Tracks = result.Tracks.Concat(more.Tracks).ToArray(),
                ContinuationToken = more.ContinuationToken
            };
        }

        CancellationTokenSource? staleRest;
        lock (_stateGate)
        {
            if (generation != _queueGeneration || _state.CurrentTrack?.VideoId != seed)
            {
                return;
            }

            _state.ReplaceUpcoming(result.Tracks.Where(t => t.VideoId != seed));
            _collectionRadioId = null;
            staleRest = NewQueueGenerationLocked();
            _automixPlaylistId = result.AutomixPlaylistId ?? chip.PlaylistId;
            _automixParams = result.AutomixPlaylistId is null ? chip.Params : result.AutomixParams;
            _radioContinuation = result.ContinuationToken;
            _radioContinuationPlaylistId = _automixPlaylistId;
            _lastPrefetchedVideoId = null;
            _queueChips = result.Chips.Count > 0
                ? result.Chips
                : _queueChips.Select(c => c with { IsSelected = c.Title == chip.Title }).ToArray();
        }

        CancelCollectionRest(staleRest);
        _engine.ClearPrefetchedTrack();
        NotifyQueueUpdated();
    }

    public async Task SetQueueAsync(
        IReadOnlyList<Track> tracks,
        int startIndex = 0,
        string? sourcePlaylistId = null,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task<IReadOnlyList<Track>>>? loadRemaining = null,
        bool shuffleRemaining = false)
    {
        Track? toPlay;
        int generation;
        CancellationTokenSource? staleRest;
        CancellationToken restToken = default;
        lock (_stateGate)
        {
            _collectionRadioId = QueueOrderState.CollectionRadioId(sourcePlaylistId);
            _state.SetQueue(tracks, startIndex);
            staleRest = NewQueueGenerationLocked();
            generation = _queueGeneration;
            if (loadRemaining is not null && _state.CurrentTrack is not null)
            {
                _collectionRestCts = new CancellationTokenSource();
                restToken = _collectionRestCts.Token;
            }

            _automixPlaylistId = null;
            _automixParams = null;
            _radioContinuation = null;
            _lastPrefetchedVideoId = null;
            _queueSourceTitle = null;
            _queueChips = [];
            toPlay = _state.CurrentTrack;
        }

        CancelCollectionRest(staleRest);
        _engine.ClearPrefetchedTrack();
        NotifyQueueUpdated();

        if (toPlay is not null)
        {
            // The first song starts with the rows that were loaded; the rest follows.
            if (loadRemaining is not null)
            {
                var pending = AppendCollectionRestAsync(loadRemaining, generation, shuffleRemaining, restToken);
                lock (_stateGate)
                {
                    if (generation == _queueGeneration && !pending.IsCompleted)
                    {
                        _pendingCollectionRest = (pending, generation);
                    }
                }
            }

            await OpenTrackAsync(toPlay, autoAdvanced: false, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _engine.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// After a queue edit: when the track after the current one is no longer
    /// <paramref name="nextBefore"/>, forgets the gapless prefetch so the new next track is
    /// pre-warmed instead. The caller clears the engine's prefetched item outside the lock.
    /// Must be called under <see cref="_stateGate"/>.
    /// </summary>
    private bool InvalidatePrefetchIfNextChanged(Track? nextBefore)
    {
        if (QueueOrderState.IsSameQueueEntry(nextBefore, _state.NextTrack))
        {
            return false;
        }

        _lastPrefetchedVideoId = null;
        return true;
    }

    /// <summary>
    /// A new queue replaces the current one (must be called under <see cref="_stateGate"/>): results
    /// requested for the previous queue (radio pages, the rest of a long collection) are dropped.
    /// Returns the previous collection's paging, which the caller cancels outside the lock with
    /// <see cref="CancelCollectionRest"/>.
    /// </summary>
    private CancellationTokenSource? NewQueueGenerationLocked()
    {
        _queueGeneration++;
        _pendingCollectionRest = null;
        var stale = _collectionRestCts;
        _collectionRestCts = null;
        return stale;
    }

    private static void CancelCollectionRest(CancellationTokenSource? stale)
    {
        if (stale is null)
        {
            return;
        }

        try
        {
            stale.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Loads the rest of the album/playlist this queue was started from and adds it, unless another
    /// queue was started meanwhile. Never throws: a failed load leaves the queue as it was.
    /// </summary>
    private async Task AppendCollectionRestAsync(
        Func<CancellationToken, Task<IReadOnlyList<Track>>> loadRemaining,
        int generation,
        bool scatter,
        CancellationToken cancellationToken)
    {
        try
        {
            var rest = await loadRemaining(cancellationToken).ConfigureAwait(false);
            var playable = rest.Where(static t => t.IsAvailable).ToList();
            int added;
            bool nextChanged;
            lock (_stateGate)
            {
                if (generation != _queueGeneration)
                {
                    DiagLog.Write("Queue", "Dropped the rest of a collection loaded for a previous queue.");
                    return;
                }

                var nextBefore = _state.NextTrack;
                added = _state.AppendCollectionRest(playable, scatter);
                nextChanged = InvalidatePrefetchIfNextChanged(nextBefore);
            }

            if (added > 0)
            {
                DiagLog.Write("Queue", $"Appended the remaining {added} collection tracks.");
                if (nextChanged)
                {
                    _engine.ClearPrefetchedTrack();
                }

                NotifyQueueUpdated();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DiagLog.Write("Queue", "Stopped loading the rest of a collection: another queue was started.");
        }
        catch (Exception ex)
        {
            DiagLog.Write("Queue", $"Loading the rest of the collection failed: {ex.Message}");
        }
        finally
        {
            lock (_stateGate)
            {
                if (_pendingCollectionRest?.Generation == generation)
                {
                    _pendingCollectionRest = null;
                }

                if (generation == _queueGeneration)
                {
                    _collectionRestCts = null;
                }
            }
        }
    }

    public async Task PlaySingleTrackAsync(Track track, bool startRadio = true, CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? staleRest;
        lock (_stateGate)
        {
            _state.SetQueue(new[] { track }, 0);
            _collectionRadioId = null;
            staleRest = NewQueueGenerationLocked();
            _automixPlaylistId = startRadio ? $"RDAMVM{track.VideoId}" : null;
            _automixParams = null;
            _radioContinuation = null;
            _lastPrefetchedVideoId = null;
            _queueSourceTitle = null;
            _queueChips = [];
        }

        CancelCollectionRest(staleRest);
        _engine.ClearPrefetchedTrack();
        NotifyQueueUpdated();

        await OpenTrackAsync(track, autoAdvanced: false, cancellationToken).ConfigureAwait(false);

        if (startRadio)
        {
            _ = ExtendRadioQueueAsync(track.VideoId, $"RDAMVM{track.VideoId}", null);
        }
    }

    public async Task PlayMixAsync(string playlistId, string? seedVideoId = null, string? paramsToken = null, CancellationToken cancellationToken = default)
    {
        var result = await _innerTube.GetWatchNextQueueAsync(seedVideoId, playlistId, paramsToken, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        // The first page can be just the seed; the mix itself is behind the radio continuation.
        if (result.Tracks.Count <= 1 && !string.IsNullOrWhiteSpace(result.ContinuationToken))
        {
            var more = await _innerTube.GetWatchNextQueueAsync(seedVideoId, playlistId, paramsToken, result.ContinuationToken, cancellationToken)
                .ConfigureAwait(false);
            result = more with { Tracks = result.Tracks.Concat(more.Tracks.Where(t => result.Tracks.All(r => r.VideoId != t.VideoId))).ToArray() };
        }

        if (result.Tracks.Count == 0)
        {
            throw new InvalidOperationException(Loc.Get("Playback_MixLoadFailed"));
        }

        var startIndex = 0;
        if (!string.IsNullOrWhiteSpace(seedVideoId))
        {
            var seedIndex = result.Tracks.ToList().FindIndex(t => t.VideoId == seedVideoId);
            startIndex = seedIndex >= 0 ? seedIndex : 0;
        }

        Track? toPlay;
        CancellationTokenSource? staleRest;
        lock (_stateGate)
        {
            _state.SetQueue(result.Tracks, startIndex);
            _collectionRadioId = null;
            staleRest = NewQueueGenerationLocked();

            // Keep extending the same mix as the queue runs out.
            _automixPlaylistId = result.AutomixPlaylistId ?? playlistId;
            _automixParams = result.AutomixPlaylistId is null ? paramsToken : result.AutomixParams;
            _radioContinuation = result.ContinuationToken;
            _radioContinuationPlaylistId = _automixPlaylistId;
            _lastPrefetchedVideoId = null;
            _queueSourceTitle = result.SourceTitle;
            _queueChips = result.Chips;
            toPlay = _state.CurrentTrack;
        }

        CancelCollectionRest(staleRest);
        _engine.ClearPrefetchedTrack();
        NotifyQueueUpdated();

        if (toPlay is not null)
        {
            await OpenTrackAsync(toPlay, autoAdvanced: false, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task PlayAtIndexAsync(int index, CancellationToken cancellationToken = default)
    {
        Track? toPlay = null;
        lock (_stateGate)
        {
            if (_state.TrySelectIndex(index))
            {
                toPlay = _state.CurrentTrack;
                _lastPrefetchedVideoId = null;
            }
        }

        if (toPlay is null)
        {
            return;
        }

        _engine.ClearPrefetchedTrack();
        NotifyQueueUpdated();
        await OpenTrackAsync(toPlay, autoAdvanced: false, cancellationToken).ConfigureAwait(false);
        MaybeExtendRadioIfNearEnd();
    }

    public Task EnqueueNextAsync(Track track, CancellationToken cancellationToken = default)
    {
        var shouldStart = false;
        lock (_stateGate)
        {
            shouldStart = _state.Items.Count == 0;
            _state.EnqueueNext(track);
            _lastPrefetchedVideoId = null;
        }

        _engine.ClearPrefetchedTrack();
        NotifyQueueUpdated();
        return shouldStart ? OpenTrackAsync(track, autoAdvanced: false, cancellationToken) : Task.CompletedTask;
    }

    public Task EnqueueLastAsync(Track track, CancellationToken cancellationToken = default)
    {
        var shouldStart = false;
        bool nextChanged;
        lock (_stateGate)
        {
            shouldStart = _state.Items.Count == 0;
            var nextBefore = _state.NextTrack;
            _state.EnqueueLast(track);

            // On the last track with Repeat All, the pre-warmed next item is the wrap-around to
            // the first track; the added one now comes before it.
            nextChanged = InvalidatePrefetchIfNextChanged(nextBefore);
        }

        if (nextChanged)
        {
            _engine.ClearPrefetchedTrack();
        }

        NotifyQueueUpdated();
        return shouldStart ? OpenTrackAsync(track, autoAdvanced: false, cancellationToken) : Task.CompletedTask;
    }

    public Task EnqueueRangeAsync(IReadOnlyList<Track> tracks, bool playNext, CancellationToken cancellationToken = default)
    {
        if (tracks.Count == 0)
        {
            return Task.CompletedTask;
        }

        Track? toStart;
        bool nextChanged;
        lock (_stateGate)
        {
            var nextBefore = _state.NextTrack;
            var wasEmpty = playNext ? _state.EnqueueNextRange(tracks) : _state.EnqueueLastRange(tracks);
            toStart = wasEmpty ? _state.CurrentTrack : null;
            nextChanged = InvalidatePrefetchIfNextChanged(nextBefore);
        }

        if (nextChanged)
        {
            _engine.ClearPrefetchedTrack();
        }

        NotifyQueueUpdated();
        return toStart is not null ? OpenTrackAsync(toStart, autoAdvanced: false, cancellationToken) : Task.CompletedTask;
    }

    public Task MoveAsync(int oldIndex, int newIndex, CancellationToken cancellationToken = default)
    {
        bool moved;
        lock (_stateGate)
        {
            moved = _state.Move(oldIndex, newIndex);
            if (moved)
            {
                _lastPrefetchedVideoId = null;
            }
        }

        if (moved)
        {
            _engine.ClearPrefetchedTrack();
            NotifyQueueUpdated();
        }

        return Task.CompletedTask;
    }

    public async Task RemoveAtAsync(int index, CancellationToken cancellationToken = default)
    {
        bool removed;
        bool removedCurrent;
        Track? nextTrack;

        lock (_stateGate)
        {
            removed = _state.RemoveAt(index, out removedCurrent);
            nextTrack = _state.CurrentTrack;
            _lastPrefetchedVideoId = null;
        }

        if (!removed)
        {
            return;
        }

        _engine.ClearPrefetchedTrack();
        NotifyQueueUpdated();

        if (removedCurrent)
        {
            if (nextTrack is not null)
            {
                await OpenTrackAsync(nextTrack, autoAdvanced: false, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _engine.StopAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? staleRest;
        lock (_stateGate)
        {
            _state.Clear();
            _collectionRadioId = null;
            staleRest = NewQueueGenerationLocked();
            _automixPlaylistId = null;
            _automixParams = null;
            _radioContinuation = null;
            _lastPrefetchedVideoId = null;
            _queueSourceTitle = null;
            _queueChips = [];
        }

        CancelCollectionRest(staleRest);
        _engine.ClearPrefetchedTrack();
        NotifyQueueUpdated();
        await _engine.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task NextAsync(CancellationToken cancellationToken = default)
    {
        await AdvanceInternalAsync(fromTrackEnded: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task PreviousAsync(CancellationToken cancellationToken = default)
    {
        var currentPos = _engine.CurrentSnapshot.Position;
        bool moved;
        bool restartCurrentOnly;
        Track? target = null;

        lock (_stateGate)
        {
            moved = _state.TryGoPrevious(currentPos, out _, out restartCurrentOnly);
            if (moved && !restartCurrentOnly)
            {
                target = _state.CurrentTrack;
                _lastPrefetchedVideoId = null;
            }
        }

        if (!moved)
        {
            return;
        }

        if (restartCurrentOnly)
        {
            await _engine.SeekAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            await _engine.PlayAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        _engine.ClearPrefetchedTrack();
        NotifyQueueUpdated();
        if (target is not null)
        {
            await OpenTrackAsync(target, autoAdvanced: false, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task ToggleShuffleAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateGate)
        {
            _state.SetShuffle(!_state.IsShuffleEnabled);
            _lastPrefetchedVideoId = null;
        }

        _engine.ClearPrefetchedTrack();
        NotifyQueueUpdated();
        return Task.CompletedTask;
    }

    public Task CycleRepeatModeAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateGate)
        {
            // Repeat One makes the current track its own "next"; leaving it brings the real next
            // track back, which has to be pre-warmed (and attached for gapless) again.
            var nextBefore = _state.NextTrack;
            _state.CycleRepeatMode();
            InvalidatePrefetchIfNextChanged(nextBefore);
        }

        // The engine detaches the gapless next item for Repeat One and re-attaches the pre-warmed
        // one when it is left (SetQueueMetadata), so nothing is cleared here.
        NotifyQueueUpdated();
        return Task.CompletedTask;
    }

    public void UpdateTrackLikeState(string videoId, bool isLiked)
    {
        Track? updatedCurrent = null;
        bool changed;
        lock (_stateGate)
        {
            changed = _state.UpdateTrackLikeState(videoId, isLiked);
            updatedCurrent = _state.CurrentTrack;
        }

        if (updatedCurrent is not null && string.Equals(updatedCurrent.VideoId, videoId, StringComparison.Ordinal))
        {
            _engine.UpdateCurrentTrackMetadata(updatedCurrent);
        }

        if (changed)
        {
            NotifyQueueUpdated();
        }
    }

    public Task RestorePersistedStateAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _restoreStarted, 1) == 1)
        {
            return Task.CompletedTask;
        }

        var persisted = _stateRepo.Load();
        if (persisted is null)
        {
            // Nothing to restore; saving can start right away.
            _stateRestored = true;
            _stateRestoredTcs.TrySetResult();
            return Task.CompletedTask;
        }

        lock (_stateGate)
        {
            _state.RestoreState(
                persisted.Queue,
                persisted.CurrentIndex,
                persisted.IsShuffleEnabled,
                persisted.RepeatMode);
        }

        if (persisted.CurrentTrack is not null)
        {
            _engine.RestorePausedTrack(
                persisted.CurrentTrack,
                TimeSpan.FromMilliseconds(persisted.PositionMs),
                persisted.Volume,
                persisted.IsMuted);
        }
        else
        {
            _ = _engine.SetVolumeAsync(persisted.Volume, cancellationToken);
            _ = _engine.SetMutedAsync(persisted.IsMuted, cancellationToken);
        }

        _stateRestored = true;
        SyncEngineQueueMetadata();
        QueueChanged?.Invoke(this, EventArgs.Empty);
        _stateRestoredTcs.TrySetResult();
        return Task.CompletedTask;
    }

    public Task SavePersistedStateAsync(CancellationToken cancellationToken = default)
    {
        SavePersistedStateSync();
        return Task.CompletedTask;
    }

    /// <param name="skippingFailedTrack">
    /// Moving past a track that couldn't be played: like the end of a track (the radio continues
    /// once the queue runs out) but never repeat-one, which would open the failed track again.
    /// </param>
    private async Task AdvanceInternalAsync(bool fromTrackEnded, CancellationToken cancellationToken, bool skippingFailedTrack = false)
    {
        bool advanced;
        Track? target = null;
        bool isRepeatOneLoop = false;

        lock (_stateGate)
        {
            var prevIndex = _state.CurrentIndex;
            advanced = _state.TryAdvance(fromTrackEnded, out var nextIndex);
            if (advanced)
            {
                isRepeatOneLoop = fromTrackEnded && _state.RepeatMode == RepeatMode.One && nextIndex == prevIndex;
                target = _state.CurrentTrack;
            }
        }

        if (!advanced)
        {
            // The rest of the album/playlist is still loading: wait for it instead of ending the
            // queue or going on with radio, then try again (once: the pending load is gone by then).
            Task? pendingRest = null;
            int waitGeneration;
            lock (_stateGate)
            {
                waitGeneration = _queueGeneration;
                if (_pendingCollectionRest is { } pending)
                {
                    // One left over from an earlier queue is dropped, not waited for.
                    _pendingCollectionRest = null;
                    if (pending.Generation == _queueGeneration && !pending.Load.IsCompleted)
                    {
                        pendingRest = pending.Load;
                    }
                }
            }

            if (pendingRest is not null)
            {
                await pendingRest.ConfigureAwait(false); // Never throws.
                lock (_stateGate)
                {
                    if (waitGeneration != _queueGeneration)
                    {
                        // Another queue was started while waiting: this Next/track end belonged to
                        // the old one and must not skip the new queue's first track.
                        return;
                    }
                }

                await AdvanceInternalAsync(fromTrackEnded, cancellationToken, skippingFailedTrack).ConfigureAwait(false);
                return;
            }

            // Try extending radio automatically if track ended at end of queue (autoplay on)
            if ((fromTrackEnded || skippingFailedTrack) && _autoplayEnabled)
            {
                Track? seed;
                string? pid;
                string? pParams;
                string? collectionRadio;
                int generation;
                lock (_stateGate)
                {
                    seed = _state.CurrentTrack;
                    pid = _automixPlaylistId;
                    pParams = _automixParams;
                    collectionRadio = pid is null ? _collectionRadioId : null;
                    generation = _queueGeneration;
                }

                if (seed is not null)
                {
                    var added = 0;
                    if (collectionRadio is not null)
                    {
                        // Seeded by the album or playlist alone, like "믹스 시작" on its card.
                        added = await ExtendRadioQueueAsync(null, collectionRadio, null).ConfigureAwait(false);
                        lock (_stateGate)
                        {
                            if (generation != _queueGeneration)
                            {
                                // Another queue was started meanwhile; leave it alone.
                                return;
                            }
                        }
                    }

                    if (added == 0)
                    {
                        // No album/playlist radio, or it had nothing new.
                        added = await ExtendRadioQueueAsync(seed.VideoId, pid ?? $"RDAMVM{seed.VideoId}", pParams).ConfigureAwait(false);
                    }

                    if (added > 0)
                    {
                        await AdvanceInternalAsync(fromTrackEnded: false, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            return;
        }

        if (isRepeatOneLoop)
        {
            await _engine.SeekAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            await _engine.PlayAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        NotifyQueueUpdated();
        if (target is not null)
        {
            await OpenTrackAsync(target, autoAdvanced: true, cancellationToken).ConfigureAwait(false);
            MaybeExtendRadioIfNearEnd();
        }
    }

    /// <summary>Opens <paramref name="track"/>, remembering whether the queue got there by itself.</summary>
    private Task OpenTrackAsync(Track track, bool autoAdvanced, CancellationToken cancellationToken)
    {
        lock (_stateGate)
        {
            _autoAdvancedVideoId = autoAdvanced ? track.VideoId : null;
            if (!autoAdvanced)
            {
                _consecutiveSkips = 0;
            }
        }

        return _engine.PlayTrackAsync(track, cancellationToken);
    }

    /// <summary>The engine asks, per failure, whether the queue moves past the failed track.</summary>
    private PlaybackFailureAction DecideFailureAction(PlaybackFailure failure)
    {
        lock (_stateGate)
        {
            var videoId = failure.Track.VideoId;
            var reachedByAutoAdvance =
                string.Equals(_autoAdvancedVideoId, videoId, StringComparison.Ordinal) &&
                string.Equals(_state.CurrentTrack?.VideoId, videoId, StringComparison.Ordinal);

            // Another track to go to: the queue's next one (not the failed track again, as repeat-all on
            // a one-track queue would be), or a radio continuation once the queue has run out.
            var items = _state.Items;
            var nextIndex = _state.CurrentIndex + 1 < items.Count ? _state.CurrentIndex + 1 : 0;
            var hasNext = _state.CanGoNext && items.Count > 0 &&
                          !string.Equals(items[nextIndex].VideoId, videoId, StringComparison.Ordinal);
            hasNext |= !_state.CanGoNext && _autoplayEnabled;

            var action = PlaybackFailurePolicy.Decide(failure.Kind, reachedByAutoAdvance, hasNext, _consecutiveSkips);
            if (action == PlaybackFailureAction.SkipToNext)
            {
                _consecutiveSkips++;
            }

            DiagLog.Write(
                "Queue",
                $"'{failure.Track.Title}' failed ({failure.Kind}): {action} (auto={reachedByAutoAdvance}, hasNext={hasNext}, skipsInARow={_consecutiveSkips})");
            return action;
        }
    }

    private void OnEngineFailedTrackSkipRequested(object? sender, PlaybackFailure failure)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                lock (_stateGate)
                {
                    if (!string.Equals(_state.CurrentTrack?.VideoId, failure.Track.VideoId, StringComparison.Ordinal))
                    {
                        // The user already moved on.
                        return;
                    }
                }

                await AdvanceInternalAsync(fromTrackEnded: false, CancellationToken.None, skippingFailedTrack: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DiagLog.Write("Queue", $"Skipping past '{failure.Track.Title}' failed: {ex.Message}");
            }
        });
    }

    private void OnEngineTrackEnded(object? sender, EventArgs e)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await AdvanceInternalAsync(fromTrackEnded: true, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DiagLog.Write("Queue", $"Auto-advance failed: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// The engine rolled over to the pre-warmed next track by itself (gapless): move the queue
    /// along without opening anything.
    /// </summary>
    private void OnEngineTrackAdvanced(object? sender, Track track)
    {
        lock (_stateGate)
        {
            _autoAdvancedVideoId = track.VideoId;

            if (string.Equals(_state.NextTrack?.VideoId, track.VideoId, StringComparison.Ordinal))
            {
                _state.TryAdvance(fromTrackEnded: false, out _);
            }
            else
            {
                var index = _state.Items.ToList().FindIndex(t => t.VideoId == track.VideoId);
                if (index >= 0)
                {
                    _state.TrySelectIndex(index);
                }
            }

            _lastPrefetchedVideoId = null;
        }

        DiagLog.Write("Queue", $"Gapless advance to '{track.Title}'.");
        NotifyQueueUpdated();
        MaybeExtendRadioIfNearEnd();
    }

    private void OnEngineSnapshotChanged(object? sender, PlaybackSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        if (snapshot.Status == PlaybackStatus.Playing && Volatile.Read(ref _consecutiveSkips) != 0)
        {
            lock (_stateGate)
            {
                _consecutiveSkips = 0;
            }
        }

        // Gapless pre-warming ~18 seconds before current track finishes
        if (snapshot.Status == PlaybackStatus.Playing &&
            snapshot.Duration > TimeSpan.FromSeconds(25) &&
            snapshot.Duration - snapshot.Position <= PrefetchLeadTime)
        {
            Track? next;
            string? alreadyPrefetched;
            lock (_stateGate)
            {
                next = _state.NextTrack;
                alreadyPrefetched = _lastPrefetchedVideoId;

                // Repeat One: the "next" track is the current one, which replays by seeking;
                // pre-warming it would only push out the real next track's pre-warmed source.
                if (next is not null &&
                    _state.RepeatMode != RepeatMode.One &&
                    !string.Equals(next.VideoId, alreadyPrefetched, StringComparison.Ordinal))
                {
                    _lastPrefetchedVideoId = next.VideoId;
                }
                else
                {
                    next = null;
                }
            }

            if (next is not null)
            {
                _ = _engine.PrefetchNextTrackAsync(next);
                NextTrackPrefetching?.Invoke(this, next);
            }
        }

        // Keep the real length of tracks that were queued without one (see
        // AudioPlaybackEngine.StampCurrentTrackDuration) so it survives an app restart.
        var durationLearned = false;
        if (snapshot.CurrentTrack is { Duration: var learned } current && learned > TimeSpan.Zero)
        {
            lock (_stateGate)
            {
                durationLearned = _state.UpdateMissingTrackDuration(current.VideoId, learned);
            }
        }

        // Debounce state persistence on pause/stop, and when a track's length was just learned
        if (durationLearned || snapshot.Status is PlaybackStatus.Paused or PlaybackStatus.Stopped)
        {
            ScheduleDebouncedSave();
        }
    }

    private void MaybeExtendRadioIfNearEnd()
    {
        if (!_autoplayEnabled)
        {
            return;
        }

        string? seedVideoId = null;
        string? playlistId = null;
        string? paramsToken = null;

        lock (_stateGate)
        {
            var remaining = _state.Items.Count - 1 - _state.CurrentIndex;
            if (remaining <= 2 && _state.CurrentTrack is { } current && !string.IsNullOrWhiteSpace(_automixPlaylistId))
            {
                seedVideoId = current.VideoId;
                playlistId = _automixPlaylistId;
                paramsToken = _automixParams;
            }
        }

        if (seedVideoId is not null)
        {
            _ = ExtendRadioQueueAsync(seedVideoId, playlistId, paramsToken);
        }
    }

    private async Task<int> ExtendRadioQueueAsync(string? seedVideoId, string? playlistId, string? paramsToken)
    {
        if (Interlocked.CompareExchange(ref _radioExtensionInFlight, 1, 0) != 0)
        {
            return 0;
        }

        try
        {
            int generation;
            string? continuation;
            lock (_stateGate)
            {
                generation = _queueGeneration;
                continuation = string.Equals(_radioContinuationPlaylistId, playlistId, StringComparison.Ordinal)
                    ? _radioContinuation
                    : null;
            }

            var added = 0;
            var nextChanged = false;

            // A radio /next often returns only the seed track(s) already in the queue, with the
            // real recommendations behind nextRadioContinuationData. If a page adds nothing but
            // carries a new continuation, follow it once.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var nextResult = await _innerTube.GetWatchNextQueueAsync(
                    seedVideoId,
                    playlistId: playlistId,
                    paramsToken: paramsToken,
                    continuation: continuation).ConfigureAwait(false);

                lock (_stateGate)
                {
                    if (generation != _queueGeneration)
                    {
                        // The user started or cleared a queue while /next was in flight.
                        DiagLog.Write("Queue", "Dropped radio tracks requested for a previous queue.");
                        return 0;
                    }

                    if (nextResult.Tracks.Count > 0)
                    {
                        // On the last track with Repeat All the pre-warmed next item is the wrap-around
                        // to the first track; the radio tracks now come before it.
                        var nextBefore = _state.NextTrack;
                        added = _state.AppendUnique(nextResult.Tracks);
                        nextChanged |= InvalidatePrefetchIfNextChanged(nextBefore);
                    }

                    _radioContinuation = nextResult.ContinuationToken;
                    _radioContinuationPlaylistId = playlistId;

                    // The first radio page (not a continuation) carries the tuner chips.
                    if (nextResult.Chips.Count > 0)
                    {
                        _queueChips = nextResult.Chips;
                    }

                    if (!string.IsNullOrWhiteSpace(nextResult.AutomixPlaylistId))
                    {
                        _automixPlaylistId = nextResult.AutomixPlaylistId;
                        _automixParams = nextResult.AutomixParams;
                    }
                }

                if (added > 0 ||
                    string.IsNullOrWhiteSpace(nextResult.ContinuationToken) ||
                    string.Equals(nextResult.ContinuationToken, continuation, StringComparison.Ordinal))
                {
                    break;
                }

                continuation = nextResult.ContinuationToken;
            }

            if (added > 0)
            {
                DiagLog.Write("Queue", $"Appended {added} radio tracks from /next.");
                if (nextChanged)
                {
                    _engine.ClearPrefetchedTrack();
                }

                NotifyQueueUpdated();
            }

            return added;
        }
        catch (Exception ex)
        {
            DiagLog.Write("Queue", $"Radio extension failed: {ex.Message}");
            return 0;
        }
        finally
        {
            Interlocked.Exchange(ref _radioExtensionInFlight, 0);
        }
    }

    private void NotifyQueueUpdated()
    {
        SyncEngineQueueMetadata();
        QueueChanged?.Invoke(this, EventArgs.Empty);
        ScheduleDebouncedSave();
    }

    private void SyncEngineQueueMetadata()
    {
        bool shuffle;
        RepeatMode repeat;
        bool canPrev;
        bool canNext;

        lock (_stateGate)
        {
            shuffle = _state.IsShuffleEnabled;
            repeat = _state.RepeatMode;
            canPrev = _state.CanGoPrevious;
            canNext = _state.CanGoNext;
        }

        _engine.SetQueueMetadata(shuffle, repeat, canPrev, canNext);
    }

    private void ScheduleDebouncedSave()
    {
        if (!_disposed && _stateRestored)
        {
            _saveDebounceTimer.Change(TimeSpan.FromSeconds(1.5), Timeout.InfiniteTimeSpan);
        }
    }

    private void SavePersistedStateSync()
    {
        if (!_stateRestored)
        {
            return;
        }

        lock (_saveGate)
        {
            try
            {
                var snap = _engine.CurrentSnapshot;
                PersistedPlaybackState state;
                lock (_stateGate)
                {
                    state = new PersistedPlaybackState(
                        CurrentTrack: _state.CurrentTrack ?? snap.CurrentTrack,
                        PositionMs: (long)Math.Max(0, snap.Position.TotalMilliseconds),
                        Volume: snap.Volume,
                        IsMuted: snap.IsMuted,
                        IsShuffleEnabled: _state.IsShuffleEnabled,
                        RepeatMode: _state.RepeatMode,
                        CurrentIndex: _state.CurrentIndex,
                        Queue: _state.Items.ToArray());
                }

                _stateRepo.Save(state);
            }
            catch
            {
                // Non-fatal persistence error.
            }
        }
    }

    /// <summary>Synchronous save for shutdown paths (no-op until the persisted state was restored).</summary>
    public void SaveNow() => SavePersistedStateSync();

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _saveDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _saveDebounceTimer.Dispose();
            _engine.TrackEnded -= OnEngineTrackEnded;
            _engine.TrackAdvanced -= OnEngineTrackAdvanced;
            _engine.SnapshotChanged -= OnEngineSnapshotChanged;
            _engine.FailedTrackSkipRequested -= OnEngineFailedTrackSkipRequested;
            _engine.FailureActionProvider = null;
            SavePersistedStateSync();
        }
    }
}
