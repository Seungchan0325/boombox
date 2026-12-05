using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.InnerTube.Telemetry;
using Boombox.Storage;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Devices;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace Boombox.Playback;

public sealed class AudioPlaybackEngine : IAudioPlaybackEngine
{
    private sealed record PrewarmedTrackItem(
        Track Track,
        string VideoId,
        ResolvedAudioStream Stream,
        MediaSource Source,
        MediaPlaybackItem Item,
        CachingRandomAccessStream? CustomStream);

    private readonly ThreeTierStreamResolver _streamResolver;
    private readonly StreamCacheRepository _cache;
    private readonly HttpClient _streamHttpClient;
    private readonly CodecCapabilityProbe _codecProbe;
    private readonly PlaybackTelemetryReporter? _telemetry;
    private readonly IAudioOutputPresence _audioOutput;
    private readonly MediaPlayer _player;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly SemaphoreSlim _prefetchLock = new(1, 1);
    private readonly Timer _positionTimer;

    private Track? _currentTrack;
    private ResolvedAudioStream? _currentStream;
    private MediaSource? _activeMediaSource;
    private CachingRandomAccessStream? _activeCustomStream;
    private PrewarmedTrackItem? _prewarmedNext;

    // Gapless playback: the player plays a MediaPlaybackList holding the current item and, once
    // pre-warmed, the next one. When the list rolls over on its own, TrackAdvanced fires instead
    // of TrackEnded and nothing is re-opened. _listGate guards _list, _attachedNext and the swap
    // of the active media on that roll-over.
    private readonly Lock _listGate = new();
    private MediaPlaybackList? _list;
    private PrewarmedTrackItem? _attachedNext;
    private MediaPlaybackItem? _failureHandledItem;
    private TimeSpan? _pendingRestorePosition;

    private double _userVolume = 0.8;
    private bool _normalizationEnabled = true;
    private AudioQuality _streamingQuality = AudioQuality.High;
    private CodecPreference _codecPreference = CodecPreference.OpusFirst;

    private bool _isShuffleEnabled;
    private RepeatMode _repeatMode = RepeatMode.Off;
    private bool _canGoPrevious;
    private bool _canGoNext;

    private PlaybackSnapshot _snapshot = PlaybackSnapshot.Empty;
    private readonly Lock _snapshotGate = new();

    // Whether the user wants sound right now (Play/a track was started, not paused or stopped since).
    // Media Foundation's own state can't tell after a failure: losing the output device drops the
    // session to None/Paused before or while MediaFailed is raised.
    private volatile bool _playRequested;

    // Set while PlayTrackAsync resolves a new track and the previous one is still loaded: the
    // session's state, position and length (and its events) still belong to the previous track,
    // so snapshots report the new track as Opening at 0 with its own known length instead.
    private volatile bool _openingNewSource;

    // Last playback error. Kept until a new track is opened or playback is stopped, so the
    // Media Foundation state change to None that follows a failure doesn't publish "Stopped"
    // and wipe the error. Guarded by _snapshotGate.
    private string? _lastError;

    // Bumped by every user-initiated open. An open (or codec-fallback retry) that was overtaken
    // by a newer one bails out instead of replacing the newer track.
    private long _playbackGeneration;
    private CancellationTokenSource? _openCts;
    private DateTimeOffset? _playingStartedUtc;

    // PerfLog: when the current PlayTrackAsync started, and which milestones were already logged.
    private long _perfStart;
    private string? _perfVideoId;
    private int _perfOpenedLogged;
    private int _perfPlayingLogged;
    private int _opusRetryAttempted;
    private int _mp4FallbackStage;

    // Set once an AAC (fragmented MP4) stream ended at once and Opus took over; see CodecFallbackPolicy.
    private volatile bool _aacFailedThisSession;
    private int _disposed;
    private bool _subscribedDefaultChanged;

    public AudioPlaybackEngine(
        ThreeTierStreamResolver streamResolver,
        StreamCacheRepository cache,
        HttpClient streamHttpClient,
        CodecCapabilityProbe codecProbe,
        PlaybackTelemetryReporter? telemetry = null,
        IAudioOutputPresence? audioOutput = null)
    {
        _streamResolver = streamResolver;
        _cache = cache;
        _cache.IsInUse = IsStreamInUse;
        _streamHttpClient = streamHttpClient;
        _codecProbe = codecProbe;
        _telemetry = telemetry;
        _audioOutput = audioOutput ?? new MediaDeviceAudioOutputPresence();

        _player = new MediaPlayer
        {
            AudioCategory = MediaPlayerAudioCategory.Media,
            AudioDeviceType = MediaPlayerAudioDeviceType.Multimedia,
            RealTimePlayback = false,
            AutoPlay = true,
            Volume = _userVolume
        };

        _player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
        _player.PlaybackSession.NaturalDurationChanged += OnNaturalDurationChanged;
        _player.MediaOpened += OnMediaOpened;
        _player.MediaEnded += OnMediaEnded;
        _player.MediaFailed += OnMediaFailed;
        try
        {
            // Can fail on a clean or unusual Windows (e.g. Windows Sandbox); only clears a stale error.
            MediaDevice.DefaultAudioRenderDeviceChanged += OnDefaultAudioRenderDeviceChanged;
            _subscribedDefaultChanged = true;
        }
        catch (Exception ex)
        {
            Boombox.Core.DiagLog.Write("Player", $"Default device change subscription failed: {ex.Message}");
        }

        _positionTimer = new Timer(_ => PublishSnapshot(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public MediaPlayer NativePlayer => _player;
    public PlaybackSnapshot CurrentSnapshot
    {
        get
        {
            lock (_snapshotGate)
            {
                return _snapshot;
            }
        }
    }

    public TimeSpan CurrentPosition
    {
        get
        {
            if (_player.Source is null)
            {
                return CurrentSnapshot.Position;
            }

            try
            {
                return _player.PlaybackSession.Position;
            }
            catch
            {
                return CurrentSnapshot.Position;
            }
        }
    }
    public ResolvedAudioStream? CurrentResolvedStream => _currentStream;
    public event EventHandler<PlaybackSnapshot>? SnapshotChanged;
    public event EventHandler? TrackEnded;

    /// <summary>The list moved on to the pre-warmed next track without a gap (no re-open).</summary>
    public event EventHandler<Track>? TrackAdvanced;

    /// <summary>
    /// A track failed and <see cref="FailureActionProvider"/> chose to skip it: the error is published
    /// (with the skip notice) and the queue should open the next track. Raised off the UI thread.
    /// </summary>
    public event EventHandler<PlaybackFailure>? FailedTrackSkipRequested;

    /// <summary>
    /// Asked once per failure, before it is published, whether the queue moves past the track
    /// (see <see cref="PlaybackFailurePolicy.Decide"/>). Without one, playback stops on the failed track.
    /// </summary>
    public Func<PlaybackFailure, PlaybackFailureAction>? FailureActionProvider { get; set; }

    /// <summary>
    /// The pinned output device vanished mid-stream (<c>AUDCLNT_E_DEVICE_INVALIDATED</c> /
    /// <c>MF_E_AUDIO_PLAYBACK_DEVICE_INVALIDATED</c>). The engine has already reset its pipeline to a
    /// paused state at the last position on the system default device (02-native-playback.md §5.1.3).
    /// </summary>
    /// <summary>
    /// The output device died; the track was parked paused on the default device. The argument says
    /// whether it was playing before (the engine's state can't tell any more).
    /// </summary>
    public event EventHandler<bool>? AudioDeviceInvalidated;

    public AudioQuality StreamingQuality
    {
        get => _streamingQuality;
        set => _streamingQuality = value;
    }

    public CodecPreference CodecPreference
    {
        get => _codecPreference;
        set => _codecPreference = value;
    }

    /// <summary>The user's codec choice, after what this session learned about AAC playback.</summary>
    private CodecPreference EffectiveCodecPreference
        => CodecFallbackPolicy.Effective(_codecPreference, _aacFailedThisSession, _codecProbe.IsOpusSupported);

    public bool EnableLoudnessNormalization
    {
        get => _normalizationEnabled;
        set
        {
            _normalizationEnabled = value;
            ApplyVolume();
        }
    }

    public void SetQueueMetadata(bool isShuffleEnabled, RepeatMode repeatMode, bool canGoPrevious, bool canGoNext)
    {
        _isShuffleEnabled = isShuffleEnabled;
        _repeatMode = repeatMode;
        if (repeatMode == RepeatMode.One)
        {
            DetachNextFromList();
        }
        else
        {
            // Leaving Repeat One: put the still pre-warmed next track back for a gapless transition
            // (no-op when it is attached already or nothing is pre-warmed).
            TryAttachNextToList();
        }

        _canGoPrevious = canGoPrevious;
        _canGoNext = canGoNext;
        PublishSnapshot();
    }

    public void UpdateCurrentTrackMetadata(Track updatedTrack)
    {
        if (_currentTrack is not null &&
            string.Equals(_currentTrack.VideoId, updatedTrack.VideoId, StringComparison.Ordinal))
        {
            _currentTrack = updatedTrack;
            PublishSnapshot();
        }
    }

    public void RestorePausedTrack(Track track, TimeSpan position, double volume, bool isMuted)
    {
        _currentTrack = track;
        _playRequested = false;
        _pendingRestorePosition = position > TimeSpan.Zero ? position : null;
        _userVolume = Math.Clamp(volume, 0.0, 1.0);
        _player.IsMuted = isMuted;
        ApplyVolume();
        UpdateSnapshot(statusOverride: PlaybackStatus.Paused, errorMessage: null, positionOverride: position);
    }

    public async Task PrefetchNextTrackAsync(Track nextTrack, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(nextTrack.VideoId))
        {
            return;
        }

        if (!await _prefetchLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (_prewarmedNext is { VideoId: var cachedId } &&
                string.Equals(cachedId, nextTrack.VideoId, StringComparison.Ordinal) &&
                !_prewarmedNext.Stream.IsNearExpiry(DateTimeOffset.UtcNow))
            {
                // Already pre-warmed, but maybe detached meanwhile (Repeat One): attach it again.
                TryAttachNextToList();
                return;
            }

            await _codecProbe.ProbeAsync(cancellationToken).ConfigureAwait(false);
            var (resolved, source, customStream) = await ResolveAndCreateSourceAsync(
                nextTrack.VideoId,
                EffectiveCodecPreference,
                forceRefresh: false,
                bypassCustomStream: false,
                cancellationToken).ConfigureAwait(false);
            var item = new MediaPlaybackItem(source)
            {
                AutoLoadedDisplayProperties = AutoLoadedDisplayPropertyKind.None
            };
            ApplyDisplayProperties(item, nextTrack);

            DetachNextFromList();
            var old = Interlocked.Exchange(ref _prewarmedNext, new PrewarmedTrackItem(nextTrack, nextTrack.VideoId, resolved, source, item, customStream));
            DisposePrewarmed(old);
            Boombox.Core.DiagLog.Write("Player", $"Pre-warmed next track '{nextTrack.Title}' (itag={resolved.Itag})");
            TryAttachNextToList();
        }
        catch (Exception ex)
        {
            // Non-fatal: the track is opened (and its failure reported) when its turn comes.
            if (!cancellationToken.IsCancellationRequested)
            {
                Boombox.Core.DiagLog.Write(
                    "Player",
                    $"Pre-warming '{nextTrack.Title}' failed ({PlaybackFailurePolicy.Classify(ex)}): {ex.Message}");
            }
        }
        finally
        {
            _prefetchLock.Release();
        }
    }

    public void ClearPrefetchedTrack()
    {
        DetachNextFromList();
        var old = Interlocked.Exchange(ref _prewarmedNext, null);
        DisposePrewarmed(old);
    }

    /// <summary>Appends the pre-warmed next track to the playing list so it starts without a gap.</summary>
    private void TryAttachNextToList()
    {
        lock (_listGate)
        {
            var next = _prewarmedNext;
            var list = _list;
            if (next is null || list is null || _attachedNext is not null ||
                _repeatMode == RepeatMode.One ||
                string.Equals(_currentTrack?.VideoId, next.VideoId, StringComparison.Ordinal) ||
                list.Items.Count != 1)
            {
                return;
            }

            try
            {
                list.Items.Add(next.Item);
                _attachedNext = next;
                Boombox.Core.DiagLog.Write("Player", $"Queued '{next.Track.Title}' for gapless transition");
            }
            catch (Exception ex)
            {
                Boombox.Core.DiagLog.Write("Player", $"Could not queue next item: {ex.Message}");
            }
        }
    }

    /// <summary>Takes the queued next item back out of the list (queue changed, repeat-one, new open).</summary>
    private void DetachNextFromList()
    {
        lock (_listGate)
        {
            var attached = _attachedNext;
            _attachedNext = null;
            if (attached is null || _list is not { } list)
            {
                return;
            }

            try
            {
                // Already rolled over to it: the CurrentItemChanged handler owns it now.
                if (!ReferenceEquals(list.CurrentItem, attached.Item))
                {
                    list.Items.Remove(attached.Item);
                }
            }
            catch
            {
                // List already torn down.
            }
        }
    }

    /// <summary>Replaces the player's source with a fresh list holding just <paramref name="item"/>.</summary>
    private void SetSourceItem(MediaPlaybackItem item)
    {
        var list = new MediaPlaybackList
        {
            AutoRepeatEnabled = false,
            MaxPlayedItemsToKeepOpen = 1,
            // Let Media Foundation start buffering the queued next item ahead of the boundary.
            MaxPrefetchTime = TimeSpan.FromSeconds(15)
        };
        list.Items.Add(item);
        list.CurrentItemChanged += OnListCurrentItemChanged;
        list.ItemFailed += OnListItemFailed;

        lock (_listGate)
        {
            _list = list;
            _failureHandledItem = null;
        }

        _player.Source = list;
    }

    /// <summary>Drops the playing list (before Source = null / a new list).</summary>
    private void ReleaseList()
    {
        DetachNextFromList();
        lock (_listGate)
        {
            if (_list is { } list)
            {
                list.CurrentItemChanged -= OnListCurrentItemChanged;
                list.ItemFailed -= OnListItemFailed;
            }

            _list = null;
        }
    }

    private void OnListCurrentItemChanged(MediaPlaybackList sender, CurrentMediaPlaybackItemChangedEventArgs args)
    {
        PrewarmedTrackItem? advanced = null;
        MediaSource? oldSource = null;
        CachingRandomAccessStream? oldCustomStream = null;

        lock (_listGate)
        {
            if (!ReferenceEquals(sender, _list) || _attachedNext is not { } attached ||
                !ReferenceEquals(args.NewItem, attached.Item))
            {
                return;
            }

            _attachedNext = null;
            Interlocked.CompareExchange(ref _prewarmedNext, null, attached);

            if (args.Reason == MediaPlaybackItemChangedReason.Error)
            {
                // The current item failed and the list skipped ahead; the failure path decides
                // what plays next, so don't let the next track run on its own.
                _player.Pause();
                try { sender.Items.Remove(attached.Item); } catch { }
                DisposePrewarmed(attached);
                return;
            }

            advanced = attached;
            oldSource = _activeMediaSource;
            oldCustomStream = _activeCustomStream;
            _currentTrack = attached.Track;
            _currentStream = attached.Stream;
            _activeMediaSource = attached.Source;
            _activeCustomStream = attached.CustomStream;
            _playingStartedUtc = DateTimeOffset.UtcNow;
            _pendingRestorePosition = null;
            _failureHandledItem = null;
            Interlocked.Exchange(ref _opusRetryAttempted, 0);
            Interlocked.Exchange(ref _mp4FallbackStage, 0);
        }

        Boombox.Core.DiagLog.Write("Player", $"Gapless transition to '{advanced.Track.Title}' (itag={advanced.Stream.Itag})");
        ClearLastError();
        ApplyVolume();
        _telemetry?.CompleteCurrentSession();
        StartTelemetrySession(advanced.Track, advanced.Stream);

        var finishedItem = args.OldItem;
        _ = Task.Run(() =>
        {
            try { if (finishedItem is not null) { sender.Items.Remove(finishedItem); } } catch { }
            try { oldSource?.Dispose(); } catch { }
            try { oldCustomStream?.Dispose(); } catch { }
        });

        PublishSnapshot();
        TrackAdvanced?.Invoke(this, advanced.Track);
    }

    private void OnListItemFailed(MediaPlaybackList sender, MediaPlaybackItemFailedEventArgs args)
    {
        lock (_listGate)
        {
            if (!ReferenceEquals(sender, _list))
            {
                return;
            }

            // The queued next track failed: drop it; it will be opened normally when its turn comes.
            if (_attachedNext is { } attached && ReferenceEquals(args.Item, attached.Item))
            {
                _attachedNext = null;
                Interlocked.CompareExchange(ref _prewarmedNext, null, attached);
                try { sender.Items.Remove(attached.Item); } catch { }
                DisposePrewarmed(attached);
                if (attached.Stream.Source is LocalFileStreamSource)
                {
                    _streamResolver.ReportUnusable(attached.Stream);
                }

                Boombox.Core.DiagLog.Write("Player", "Queued next item failed; it will be opened normally.");
                return;
            }
        }

        var error = args.Error;
        HandlePlaybackFailure(
            args.Item,
            sourceNotSupported: error?.ErrorCode == MediaPlaybackItemErrorCode.SourceNotSupportedError,
            hresult: error?.ExtendedError?.HResult,
            message: $"{error?.ErrorCode} (0x{error?.ExtendedError?.HResult:X8})",
            mediaKind: error?.ErrorCode switch
            {
                MediaPlaybackItemErrorCode.NetworkError => PlaybackFailureKind.Network,
                MediaPlaybackItemErrorCode.DecodeError or MediaPlaybackItemErrorCode.SourceNotSupportedError => PlaybackFailureKind.Decoder,
                _ => PlaybackFailureKind.Unknown,
            });
    }

    public async Task PlayTrackAsync(Track track, CancellationToken cancellationToken = default)
    {
        var (generation, openToken, linkedCts) = BeginOpen(cancellationToken);
        _playRequested = true;
        BeginPerf(track.VideoId);
        try
        {
            await _codecProbe.ProbeAsync(openToken).ConfigureAwait(false);
            await _operationLock.WaitAsync(openToken).ConfigureAwait(false);
            try
            {
                if (!IsCurrentGeneration(generation))
                {
                    return;
                }

                _currentTrack = track;
                _pendingRestorePosition = null;
                _opusRetryAttempted = 0;
                _mp4FallbackStage = 0;
                ClearLastError();
                _openingNewSource = true;
                UpdateSnapshot(statusOverride: PlaybackStatus.Opening, errorMessage: null);

                await OpenWithTokenRetryAsync(
                    track,
                    codecPreferenceOverride: null,
                    bypassCustomStream: false,
                    startPosition: null,
                    generation,
                    openToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!openToken.IsCancellationRequested && IsCurrentGeneration(generation))
            {
                // Also a timeout: HttpClient reports it as a cancellation nobody asked for, and
                // letting it through left the player on "Opening" for good.
                if (FailOpenLocked(track, ex, startPosition: null) is { } failure)
                {
                    throw failure;
                }
            }
            finally
            {
                // Opened, failed or given up: either way the session no longer belongs to the
                // previous track's open. (A newer request manages the flag itself.)
                if (IsCurrentGeneration(generation))
                {
                    _openingNewSource = false;
                }

                _operationLock.Release();
            }
        }
        catch (OperationCanceledException) when (!IsCurrentGeneration(generation) && !cancellationToken.IsCancellationRequested)
        {
            // Superseded by a newer track request (e.g. rapid skipping); not an error.
        }
        finally
        {
            linkedCts.Dispose();
        }
    }

    private (long Generation, CancellationToken Token, CancellationTokenSource Cts) BeginOpen(CancellationToken callerToken)
    {
        var generation = Interlocked.Increment(ref _playbackGeneration);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        var previous = Interlocked.Exchange(ref _openCts, cts);
        try
        {
            previous?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The previous open already finished and disposed its source.
        }

        return (generation, cts.Token, cts);
    }

    private bool IsCurrentGeneration(long generation)
        => Interlocked.Read(ref _playbackGeneration) == generation;

    /// <summary>
    /// Opens the track; if the first attempt fails in a way a fresh player script or PO token can fix
    /// (SABR-only response, a generic UNPLAYABLE, a decipher failure, a refused URL), retries once with
    /// forceRefresh. Age, region, removed, network, … failures are final at once.
    /// </summary>
    private async Task OpenWithTokenRetryAsync(
        Track track,
        CodecPreference? codecPreferenceOverride,
        bool bypassCustomStream,
        TimeSpan? startPosition,
        long generation,
        CancellationToken cancellationToken)
    {
        try
        {
            await OpenAndPlayLockedAsync(
                track,
                forceRefresh: false,
                codecPreferenceOverride,
                bypassCustomStream,
                startPosition,
                generation,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                   IsCurrentGeneration(generation) &&
                                   PlaybackFailurePolicy.CanRetryWithFreshToken(PlaybackFailurePolicy.Classify(ex)))
        {
            Boombox.Core.DiagLog.Write("Player", $"Open failed ({PlaybackFailurePolicy.Classify(ex)}: {ex.Message}); retrying once with a PO token.");
            await OpenAndPlayLockedAsync(
                track,
                forceRefresh: true,
                codecPreferenceOverride,
                bypassCustomStream,
                startPosition,
                generation,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task PlayPauseToggleAsync(CancellationToken cancellationToken = default)
    {
        if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            _playRequested = false;
            _player.Pause();
            PublishSnapshot();
            return;
        }

        await PlayAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task PlayAsync(CancellationToken cancellationToken = default)
    {
        if (_currentTrack is null)
        {
            return;
        }

        _playRequested = true;

        // If restored from disk in paused state with no loaded MediaSource yet, open and seek now.
        if (_player.Source is null)
        {
            var restorePos = _pendingRestorePosition;
            _pendingRestorePosition = null;
            var (generation, openToken, linkedCts) = BeginOpen(cancellationToken);
            try
            {
                await _codecProbe.ProbeAsync(openToken).ConfigureAwait(false);
                await _operationLock.WaitAsync(openToken).ConfigureAwait(false);
                try
                {
                    if (IsCurrentGeneration(generation) && _currentTrack is { } track && _player.Source is null)
                    {
                        ClearLastError();
                        UpdateSnapshot(statusOverride: PlaybackStatus.Opening, errorMessage: null);
                        await OpenWithTokenRetryAsync(
                            track,
                            codecPreferenceOverride: null,
                            bypassCustomStream: false,
                            startPosition: restorePos,
                            generation,
                            openToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (!openToken.IsCancellationRequested && IsCurrentGeneration(generation) && _currentTrack is { } failedTrack)
                {
                    // Same as PlayTrackAsync: leave "Opening" so the UI stops showing a spinner.
                    if (FailOpenLocked(failedTrack, ex, restorePos) is { } failure)
                    {
                        throw failure;
                    }
                }
                finally
                {
                    _operationLock.Release();
                }
            }
            catch (OperationCanceledException) when (!IsCurrentGeneration(generation) && !cancellationToken.IsCancellationRequested)
            {
                // Superseded by a newer request.
            }
            finally
            {
                linkedCts.Dispose();
            }

            return;
        }

        _player.Play();
        PublishSnapshot();
    }

    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        _playRequested = false;
        _player.Pause();
        PublishSnapshot();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        // Abandon any open still in flight so it can't start playing after the stop.
        var (_, _, stopCts) = BeginOpen(CancellationToken.None);
        stopCts.Dispose();
        _playRequested = false;

        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _telemetry?.CompleteCurrentSession();
            _player.Pause();
            ReleaseList();
            _player.Source = null;
            _openingNewSource = false;
            DisposeActiveMediaLocked();
            ClearPrefetchedTrack();
            _currentTrack = null;
            _currentStream = null;
            _pendingRestorePosition = null;
            _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
            ClearLastError();
            UpdateSnapshot(statusOverride: PlaybackStatus.Stopped, errorMessage: null);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        if (_player.Source is null && _currentTrack is not null)
        {
            _pendingRestorePosition = position < TimeSpan.Zero ? TimeSpan.Zero : position;
            UpdateSnapshot(statusOverride: PlaybackStatus.Paused, errorMessage: null, positionOverride: _pendingRestorePosition);
            return Task.CompletedTask;
        }

        if (_player.PlaybackSession.CanSeek)
        {
            var clamped = position < TimeSpan.Zero ? TimeSpan.Zero : position;
            var dur = _player.PlaybackSession.NaturalDuration;
            if (dur > TimeSpan.Zero && clamped > dur)
            {
                clamped = dur;
            }

            _player.PlaybackSession.Position = clamped;
            PublishSnapshot();
        }

        return Task.CompletedTask;
    }

    public Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default)
    {
        _userVolume = Math.Clamp(volume, 0.0, 1.0);
        ApplyVolume();
        PublishSnapshot();
        return Task.CompletedTask;
    }

    public Task SetMutedAsync(bool isMuted, CancellationToken cancellationToken = default)
    {
        _player.IsMuted = isMuted;
        PublishSnapshot();
        return Task.CompletedTask;
    }

    public async Task SetAudioDeviceAsync(string? deviceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            _player.AudioDevice = null;
            PublishSnapshot();
            return;
        }

        Windows.Devices.Enumeration.DeviceInformation? deviceInfo;
        try
        {
            deviceInfo = await Windows.Devices.Enumeration.DeviceInformation
                .CreateFromIdAsync(deviceId)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The device is gone (unplugged since it was saved): follow the system default instead.
            Boombox.Core.DiagLog.Write("Player", $"Audio device '{deviceId}' unavailable: {ex.Message}");
            deviceInfo = null;
        }

        _player.AudioDevice = deviceInfo;
        PublishSnapshot();
    }

    private void BeginPerf(string videoId)
    {
        _perfStart = Boombox.Core.PerfLog.Start();
        _perfVideoId = videoId;
        Interlocked.Exchange(ref _perfOpenedLogged, 0);
        Interlocked.Exchange(ref _perfPlayingLogged, 0);
        Boombox.Core.PerfLog.Write("Play", $"{videoId} request");
    }

    // Opened/playing events belong to the timed track only if it is the one now loaded (a skip
    // may still be resolving while the previous track raises them).
    private bool IsPerfTrackLoaded(string videoId)
        => string.Equals(_currentStream?.VideoId, videoId, StringComparison.Ordinal);

    private async Task OpenAndPlayLockedAsync(
        Track track,
        bool forceRefresh,
        CodecPreference? codecPreferenceOverride,
        bool bypassCustomStream,
        TimeSpan? startPosition,
        long generation,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(_perfVideoId, track.VideoId, StringComparison.Ordinal))
        {
            // Opened without PlayTrackAsync (queue advance, restore): time from here.
            BeginPerf(track.VideoId);
        }

        var effectiveCodecPreference = codecPreferenceOverride ?? EffectiveCodecPreference;

        // Instant/gapless fast path: consume pre-warmed item if it matches this exact track!
        PrewarmedTrackItem? prewarmed = null;
        if (!forceRefresh && codecPreferenceOverride is null && !bypassCustomStream)
        {
            var candidate = Interlocked.Exchange(ref _prewarmedNext, null);
            if (candidate is not null &&
                string.Equals(candidate.VideoId, track.VideoId, StringComparison.Ordinal) &&
                !candidate.Stream.IsNearExpiry(DateTimeOffset.UtcNow))
            {
                prewarmed = candidate;
            }
            else if (candidate is not null)
            {
                DisposePrewarmed(candidate);
            }
        }

        ResolvedAudioStream resolved;
        MediaSource source;
        CachingRandomAccessStream? customStream;
        MediaPlaybackItem item;

        if (prewarmed is not null)
        {
            resolved = prewarmed.Stream;
            source = prewarmed.Source;
            customStream = prewarmed.CustomStream;
            item = prewarmed.Item;
            Boombox.Core.DiagLog.Write("Player", $"Using pre-warmed instant source for '{track.Title}' (itag={resolved.Itag})");
        }
        else
        {
            (resolved, source, customStream) = await ResolveAndCreateSourceAsync(
                track.VideoId,
                effectiveCodecPreference,
                forceRefresh,
                bypassCustomStream,
                cancellationToken).ConfigureAwait(false);
            item = new MediaPlaybackItem(source)
            {
                AutoLoadedDisplayProperties = AutoLoadedDisplayPropertyKind.None
            };
            ApplyDisplayProperties(item, track);
        }

        Boombox.Core.PerfLog.Write(
            "Play",
            $"{track.VideoId} source ready +{Boombox.Core.PerfLog.Ms(_perfStart)}ms ({(prewarmed is not null ? "pre-warmed" : resolved.Source.GetType().Name)}, itag={resolved.Itag})");

        if (!IsCurrentGeneration(generation) || cancellationToken.IsCancellationRequested)
        {
            // A newer track was requested while this one was resolving; don't replace it.
            try { source.Dispose(); } catch { }
            try { customStream?.Dispose(); } catch { }
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        _player.Pause();
        ReleaseList();
        _player.Source = null;

        // The previous track is gone; from here the session reports the new one.
        _openingNewSource = false;
        DisposeActiveMediaLocked();
        ClearLastError();

        _currentStream = resolved;
        _activeMediaSource = source;
        _activeCustomStream = customStream;
        _playingStartedUtc = null;
        _pendingRestorePosition = startPosition;
        ApplyVolume();

        StartTelemetrySession(track, resolved);

        SetSourceItem(item);
        _player.Play();
        PublishSnapshot();
    }

    private bool IsStreamInUse(string videoId)
        => string.Equals(_currentStream?.VideoId, videoId, StringComparison.Ordinal) ||
           string.Equals(_prewarmedNext?.VideoId, videoId, StringComparison.Ordinal);

    /// <summary>
    /// Starts the history session. A local file has no tracking URLs, so they are fetched in
    /// the background: playback doesn't wait for them, and offline they are simply skipped.
    /// </summary>
    private void StartTelemetrySession(Track track, ResolvedAudioStream stream)
    {
        var sessionId = _telemetry?.StartTrackSession(track, stream);
        if (stream.Source is not LocalFileStreamSource)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            var urls = await _streamResolver.RevalidateAsync(stream).ConfigureAwait(false);
            if (sessionId is not null && urls is not null)
            {
                _telemetry?.AttachTrackingUrls(sessionId, urls);
            }
        });
    }

    private async Task<(ResolvedAudioStream Stream, MediaSource Source, CachingRandomAccessStream? CustomStream)> ResolveAndCreateSourceAsync(
        string videoId,
        CodecPreference codecPreference,
        bool forceRefresh,
        bool bypassCustomStream,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var resolved = await _streamResolver.ResolveAsync(
                videoId,
                _streamingQuality,
                codecPreference,
                exactItag: null,
                forceRefresh: forceRefresh,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (resolved.Source is SabrUmpStreamSource)
            {
                const string sabr = "YouTube returned a SABR-only stream without a direct adaptive URL.";
                throw new PlaybackFailureException(PlaybackFailureKind.StreamRejected, sabr, sabr);
            }

            try
            {
                var (source, customStream) = await CreateMediaSourceAsync(resolved, codecPreference, bypassCustomStream, cancellationToken).ConfigureAwait(false);
                return (resolved, source, customStream);
            }
            catch (Exception ex) when (resolved.Source is LocalFileStreamSource && ex is not OperationCanceledException)
            {
                // The local file can't be opened. Once reported it isn't returned again until
                // a new download replaces it, so the next pass uses the network.
                Boombox.Core.DiagLog.Write("Player", $"Local file unusable ({ex.Message}); streaming instead.");
                _streamResolver.ReportUnusable(resolved);
            }
        }
    }

    /// <summary>
    /// If the failed track was playing from a local file, stops using that file and continues from the
    /// network at <paramref name="position"/>.
    /// </summary>
    private bool TryRecoverFromLocalFile(TimeSpan position)
    {
        if (_currentStream is not { Source: LocalFileStreamSource } cached || _currentTrack is not { } track)
        {
            return false;
        }

        Boombox.Core.DiagLog.Write("Player", $"Local file failed to play at {position}; streaming instead.");
        _streamResolver.ReportUnusable(cached);
        RetryPlaybackAsync(
            track,
            codecPreferenceOverride: null,
            bypassCustomStream: false,
            startPosition: position > TimeSpan.Zero ? position : null);
        return true;
    }

    private async Task<(MediaSource Source, CachingRandomAccessStream? CustomStream)> CreateMediaSourceAsync(
        ResolvedAudioStream resolved,
        CodecPreference effectiveCodecPreference,
        bool bypassCustomStream,
        CancellationToken cancellationToken)
    {
        if (resolved.Source is LocalFileStreamSource localFile)
        {
            var file = await Windows.Storage.StorageFile
                .GetFileFromPathAsync(localFile.FilePath)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);
            return (MediaSource.CreateFromStorageFile(file), null);
        }

        if (!bypassCustomStream && resolved.Source is DirectHttpStreamSource && resolved.ContentLength > 0)
        {
            var customStream = new CachingRandomAccessStream(
                resolved,
                _streamHttpClient,
                _streamResolver,
                _streamingQuality,
                effectiveCodecPreference,
                _cache);

            return (MediaSource.CreateFromStream(customStream, resolved.MimeType), customStream);
        }

        if (resolved.Source is DirectHttpStreamSource fallbackHttp)
        {
            return (MediaSource.CreateFromUri(fallbackHttp.Url), null);
        }

        throw new NotSupportedException($"Unsupported stream source type: {resolved.Source.GetType().Name}");
    }

    private static void ApplyDisplayProperties(MediaPlaybackItem item, Track track)
    {
        var props = item.GetDisplayProperties();
        props.Type = MediaPlaybackType.Music;
        props.MusicProperties.Title = track.Title;
        props.MusicProperties.Artist = track.ArtistsDisplay;
        props.MusicProperties.AlbumTitle = track.Album?.Title ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(track.ThumbnailUrl) &&
            Uri.TryCreate(track.ThumbnailUrl, UriKind.Absolute, out var thumbUri))
        {
            props.Thumbnail = RandomAccessStreamReference.CreateFromUri(thumbUri);
        }

        item.ApplyDisplayProperties(props);
    }

    private void ApplyVolume()
    {
        _player.Volume = VolumeNormalizationPolicy.ComputeEffectiveVolume(
            _userVolume,
            _currentStream?.LoudnessDb ?? _currentTrack?.LoudnessDb,
            _normalizationEnabled);
    }

    private void OnMediaOpened(MediaPlayer sender, object args)
    {
        MediaPlaybackItem? item;
        lock (_listGate)
        {
            item = _list?.CurrentItem;
        }

        Boombox.Core.DiagLog.Write(
            "Player",
            $"MediaOpened: dur={sender.PlaybackSession.NaturalDuration} canSeek={sender.PlaybackSession.CanSeek} audioTracks={item?.AudioTracks.Count ?? -1} vol={sender.Volume:F2} muted={sender.IsMuted} dev={sender.AudioDevice?.Name ?? "(default)"}");

        StampCurrentTrackDuration(sender.PlaybackSession.NaturalDuration);
        if (_perfVideoId is { } openedId && IsPerfTrackLoaded(openedId) && Interlocked.Exchange(ref _perfOpenedLogged, 1) == 0)
        {
            Boombox.Core.PerfLog.Write("Play", $"{openedId} opened +{Boombox.Core.PerfLog.Ms(_perfStart)}ms");
        }

        if (_pendingRestorePosition is { } restorePos &&
            restorePos > TimeSpan.Zero &&
            sender.PlaybackSession.CanSeek)
        {
            _pendingRestorePosition = null;
            var dur = sender.PlaybackSession.NaturalDuration;
            if (dur <= TimeSpan.Zero || restorePos < dur - TimeSpan.FromSeconds(2))
            {
                sender.PlaybackSession.Position = restorePos;
            }
        }
    }

    private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args)
    {
        Boombox.Core.DiagLog.Write(
            "Player",
            $"StateChanged: {sender.PlaybackState} pos={sender.Position} dur={sender.NaturalDuration}");
        if (sender.PlaybackState == MediaPlaybackState.Playing)
        {
            _playingStartedUtc ??= DateTimeOffset.UtcNow;
            if (_perfVideoId is { } playingId && IsPerfTrackLoaded(playingId) && Interlocked.Exchange(ref _perfPlayingLogged, 1) == 0)
            {
                Boombox.Core.PerfLog.Write("Play", $"{playingId} playing +{Boombox.Core.PerfLog.Ms(_perfStart)}ms");
            }

            _positionTimer.Change(TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
        }
        else
        {
            _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        PublishSnapshot();
    }

    private void OnNaturalDurationChanged(MediaPlaybackSession sender, object args)
    {
        StampCurrentTrackDuration(sender.NaturalDuration);
        PublishSnapshot();
    }

    /// <summary>
    /// Tracks from feed cards often have no Duration. Once the opened media reports its real length,
    /// copy it onto the current track so snapshots (and the persisted queue, via the controller)
    /// keep it: after an app restart the restored, not-yet-opened track still shows its length.
    /// </summary>
    private void StampCurrentTrackDuration(TimeSpan naturalDuration)
    {
        // While a new track opens, the session's length is the previous track's.
        if (!_openingNewSource && naturalDuration > TimeSpan.Zero && _currentTrack is { } track && track.Duration <= TimeSpan.Zero)
        {
            _currentTrack = track with { Duration = naturalDuration };
        }
    }

    private void OnMediaEnded(MediaPlayer sender, object args)
    {
        var naturalDuration = sender.PlaybackSession.NaturalDuration;
        var elapsed = _playingStartedUtc is { } started
            ? DateTimeOffset.UtcNow - started
            : TimeSpan.Zero;

        Boombox.Core.DiagLog.Write("Player", $"MediaEnded: pos={sender.PlaybackSession.Position} dur={naturalDuration} elapsedMs={elapsed.TotalMilliseconds:F0}");
        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);

        if (_openingNewSource)
        {
            // The previous track ran out while the next one the user picked is opening: that one
            // plays next, so the queue must not advance past it.
            Boombox.Core.DiagLog.Write("Player", "Previous track ended while a new one is opening; ignored.");
            return;
        }

        lock (_listGate)
        {
            if (_failureHandledItem is not null)
            {
                // The list ran out because its item failed; the failure path already reacted.
                return;
            }
        }

        // Windows Media Foundation's inbox MP4 source can open YouTube's fragmented ftypdash (itag 141/140)
        // streams and immediately jump to EOF in <1.5s without decoding audio. Detect and recover cleanly.
        if (_currentStream is { MimeType: var mime } &&
            mime.Contains("mp4", StringComparison.OrdinalIgnoreCase) &&
            naturalDuration >= TimeSpan.FromSeconds(10) &&
            elapsed < TimeSpan.FromSeconds(1.5) &&
            _currentTrack is { } track)
        {
            if (TryRecoverFromLocalFile(TimeSpan.Zero))
            {
                return;
            }

            var stage = Interlocked.Increment(ref _mp4FallbackStage);
            if (stage == 1 && _codecProbe.IsOpusSupported)
            {
                Boombox.Core.DiagLog.Write("Player", "Detected ftypdash instant-EOF on audio/mp4; retrying with OpusFirst (and using Opus for the rest of the session).");
                _aacFailedThisSession = true;

                // Media Foundation read the whole AAC file looking for samples; keep it out of the
                // smart cache (it would fail the same way), and drop it if it got there first.
                _activeCustomStream?.DoNotCache();
                if (_currentStream is { Source: DirectHttpStreamSource } failedStream)
                {
                    _streamResolver.ReportUnusable(failedStream);
                }

                RetryPlaybackAsync(track, CodecPreference.OpusFirst, bypassCustomStream: false);
                return;
            }

            if (stage == 1 && _activeCustomStream is not null)
            {
                Boombox.Core.DiagLog.Write("Player", "Detected ftypdash instant-EOF on audio/mp4 without Opus; retrying via direct URI.");
                RetryPlaybackAsync(track, codecPreferenceOverride: null, bypassCustomStream: true);
                return;
            }

            ParkFailedTrack(track);
            ReportFailure(track, PlaybackFailureKind.Decoder, "ftypdash instant EOF on audio/mp4", Loc.Get("Playback_Mp4DecoderFailed"));
            return;
        }

        _telemetry?.CompleteCurrentSession();
        UpdateSnapshot(statusOverride: PlaybackStatus.Stopped, errorMessage: null);
        TrackEnded?.Invoke(this, EventArgs.Empty);
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        MediaPlaybackItem? item;
        lock (_listGate)
        {
            item = _list?.CurrentItem;
        }

        var message = !string.IsNullOrWhiteSpace(args.ErrorMessage)
            ? $"{args.Error}: {args.ErrorMessage}"
            : $"{args.Error} (0x{args.ExtendedErrorCode?.HResult:X8})";
        HandlePlaybackFailure(
            item,
            args.Error == MediaPlayerError.SourceNotSupported,
            args.ExtendedErrorCode?.HResult,
            message,
            args.Error switch
            {
                MediaPlayerError.NetworkError => PlaybackFailureKind.Network,
                MediaPlayerError.DecodingError or MediaPlayerError.SourceNotSupported => PlaybackFailureKind.Decoder,
                _ => PlaybackFailureKind.Unknown,
            });
    }

    /// <summary>
    /// A failure of the playing item, reported by MediaPlayer.MediaFailed or by the list's
    /// ItemFailed (either or both may fire for a list source); handled once per item.
    /// </summary>
    private void HandlePlaybackFailure(MediaPlaybackItem? item, bool sourceNotSupported, int? hresult, string message, PlaybackFailureKind mediaKind)
    {
        lock (_listGate)
        {
            if (item is not null && ReferenceEquals(item, _failureHandledItem))
            {
                return;
            }

            _failureHandledItem = item;
        }

        if (_openingNewSource)
        {
            // The previous track's source failed while the next one is opening (it is released as
            // soon as that one is ready): not a failure of the track now shown.
            Boombox.Core.DiagLog.Write("Player", $"MediaFailed of the previous track while opening a new one; ignored: {message}");
            return;
        }

        DetachNextFromList();
        Boombox.Core.DiagLog.Write("Player", $"MediaFailed: {message}");
        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);

        var isDeviceLoss = hresult is { } code && AudioDeviceRecoveryPolicy.IsDeviceInvalidatedHResult(code);

        // Losing the output device says nothing about the file, so the file stays in use.
        // If the file failed before opening, the resume position hasn't been applied yet.
        if (!isDeviceLoss && TryRecoverFromLocalFile(_pendingRestorePosition ?? _snapshot.Position))
        {
            return;
        }

        if (_currentTrack is { } track)
        {
            var action = UnsupportedSourcePolicy.Decide(
                sourceNotSupported,
                _currentStream?.MimeType,
                Volatile.Read(ref _opusRetryAttempted) != 0,
                _audioOutput);

            if (action == UnsupportedSourceAction.NoAudioOutput)
            {
                // Not an Opus problem: AAC would fail the same way, and Opus must stay on for later.
                Boombox.Core.DiagLog.Write("Player", "SourceNotSupported with no audio output device; keeping Opus, not retrying.");
                ParkFailedTrack(track);
                ReportFailure(track, PlaybackFailureKind.NoAudioOutput, message);
                return;
            }

            if (action == UnsupportedSourceAction.RetryWithAac &&
                Interlocked.Exchange(ref _opusRetryAttempted, 1) == 0)
            {
                _codecProbe.DisableOpusForSession();
                RetryPlaybackAsync(track, CodecPreference.AacFirst, bypassCustomStream: false);
                return;
            }
        }

        if (isDeviceLoss && _currentTrack is { } lostTrack)
        {
            ResetPipelineAfterDeviceLoss(lostTrack);
            return;
        }

        // Media Foundation only says "network" or "unknown"; the stream knows what really happened
        // (a 403 after the refresh, a timeout, the track turning age-restricted on refresh, …).
        var kind = mediaKind;
        var detail = message;
        if (_activeCustomStream?.LastFetchError is { } fetchError &&
            PlaybackFailurePolicy.Classify(fetchError) is var fetchKind and not PlaybackFailureKind.Unknown)
        {
            kind = fetchKind;
            detail = $"{message}; {(fetchError as PlaybackFailureException)?.Detail ?? fetchError.Message}";
        }

        if (_currentTrack is not { } failedTrack)
        {
            SetError(PlaybackFailurePolicy.Describe(kind, detail));
            return;
        }

        ParkFailedTrack(failedTrack);
        ReportFailure(failedTrack, kind, detail);
    }

    /// <summary>
    /// An open of <paramref name="track"/> failed for good (the caller holds the operation lock):
    /// stops whatever was still loaded, publishes the classified error and asks the queue what to do.
    /// Returns the exception for the caller, or null when the queue skips past the track (not an error
    /// for whoever asked to play it: the next track is on its way).
    /// </summary>
    private PlaybackFailureException? FailOpenLocked(Track track, Exception ex, TimeSpan? startPosition)
    {
        var kind = PlaybackFailurePolicy.Classify(ex);
        var detail = (ex as PlaybackFailureException)?.Detail ?? ex.Message;
        Boombox.Core.DiagLog.Write("Player", $"Open of {track.VideoId} failed: {ex.GetType().Name}: {ex.Message}");

        // The previous track may still be loaded (Next while it played): it must not keep playing
        // under the failed track's title, and Play has to open the failed track again.
        _telemetry?.CompleteCurrentSession();
        _player.Pause();
        ReleaseList();
        _player.Source = null;
        _openingNewSource = false;
        DisposeActiveMediaLocked();
        _currentStream = null;
        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _pendingRestorePosition = startPosition;

        var (failure, skipped) = ReportFailure(track, kind, detail);
        return skipped ? null : new PlaybackFailureException(kind, failure.Message, detail, ex);
    }

    /// <summary>
    /// Publishes a final failure of <paramref name="track"/>: the classified message, a log line and,
    /// if the queue chooses to, a skip to the next track.
    /// </summary>
    private (PlaybackFailure Failure, bool Skipped) ReportFailure(Track track, PlaybackFailureKind kind, string? detail, string? messageOverride = null)
    {
        var failure = new PlaybackFailure(track, kind, messageOverride ?? PlaybackFailurePolicy.Describe(kind, detail), detail);
        var action = PlaybackFailureAction.Stop;
        try
        {
            action = FailureActionProvider?.Invoke(failure) ?? PlaybackFailureAction.Stop;
        }
        catch (Exception ex)
        {
            Boombox.Core.DiagLog.Write("Player", $"Failure decision failed: {ex.Message}");
        }

        var skipped = action == PlaybackFailureAction.SkipToNext;
        if (skipped)
        {
            failure = failure with { Message = PlaybackFailurePolicy.DescribeSkipped(failure.Message) };
        }

        Boombox.Core.DiagLog.Write(
            "Player",
            $"Playback failed: {track.VideoId} '{track.Title}' kind={kind} action={action} detail={detail}");
        SetError(failure.Message);

        if (skipped)
        {
            try
            {
                FailedTrackSkipRequested?.Invoke(this, failure);
            }
            catch (Exception ex)
            {
                Boombox.Core.DiagLog.Write("Player", $"Skipping the failed track failed: {ex.Message}");
            }
        }

        return (failure, skipped);
    }

    /// <summary>
    /// The WASAPI session died with the device: drop the broken source, fall back to the default
    /// device and park the track paused at its last position. The next Play re-opens and seeks.
    /// </summary>
    private void ResetPipelineAfterDeviceLoss(Track track)
    {
        var position = _snapshot.Position;

        // Read before the track is parked paused below (afterwards every state reads "paused").
        var wasPlaying = _playRequested;
        _ = Task.Run(async () =>
        {
            await _operationLock.WaitAsync().ConfigureAwait(false);
            try
            {
                _player.AudioDevice = null;
                ReleaseList();
                _player.Source = null;
                DisposeActiveMediaLocked();
                RestorePausedTrack(track, position, _userVolume, _player.IsMuted);
            }
            catch (Exception ex)
            {
                Boombox.Core.DiagLog.Write("Player", $"Device-loss recovery failed: {ex.Message}");
            }
            finally
            {
                _operationLock.Release();
            }

            AudioDeviceInvalidated?.Invoke(this, wasPlaying);
        });
    }

    /// <summary>
    /// Drops the failed source and keeps the track where it was, so the next Play (once a device is
    /// back, the network works again, …) opens it again instead of resuming a dead source. The error
    /// stays shown. Runs after the failure event, off the Media Foundation callback.
    /// </summary>
    private void ParkFailedTrack(Track track)
    {
        var position = _pendingRestorePosition ?? _snapshot.Position;
        var generation = Interlocked.Read(ref _playbackGeneration);
        _ = Task.Run(async () =>
        {
            await _operationLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsCurrentGeneration(generation) ||
                    !string.Equals(_currentTrack?.VideoId, track.VideoId, StringComparison.Ordinal))
                {
                    return;
                }

                ReleaseList();
                _player.Source = null;
                DisposeActiveMediaLocked();
                _pendingRestorePosition = position > TimeSpan.Zero ? position : null;
                PublishSnapshot();
            }
            catch (Exception ex)
            {
                Boombox.Core.DiagLog.Write("Player", $"Failed-track cleanup failed: {ex.Message}");
            }
            finally
            {
                _operationLock.Release();
            }
        });
    }

    private void OnDefaultAudioRenderDeviceChanged(object? sender, DefaultAudioRenderDeviceChangedEventArgs args)
    {
        if (args.Role != AudioDeviceRole.Default || string.IsNullOrEmpty(args.Id))
        {
            return;
        }

        // A device is back: drop the "no audio output" error so the track shows paused and Play works.
        var message = Loc.Get("Playback_NoAudioOutput");
        lock (_snapshotGate)
        {
            if (!string.Equals(_lastError, message, StringComparison.Ordinal))
            {
                return;
            }

            _lastError = null;
        }

        Boombox.Core.DiagLog.Write("Player", "Audio output device available again; cleared the no-device error.");
        PublishSnapshot();
    }

    private void RetryPlaybackAsync(
        Track track,
        CodecPreference? codecPreferenceOverride,
        bool bypassCustomStream,
        TimeSpan? startPosition = null)
    {
        // Codec or cache fallback for the track that just failed: only valid while no newer open started.
        var generation = Interlocked.Read(ref _playbackGeneration);
        _ = Task.Run(async () =>
        {
            await _operationLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsCurrentGeneration(generation) ||
                    !string.Equals(_currentTrack?.VideoId, track.VideoId, StringComparison.Ordinal))
                {
                    return;
                }

                await OpenWithTokenRetryAsync(
                    track,
                    codecPreferenceOverride,
                    bypassCustomStream,
                    startPosition,
                    generation,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    _ = FailOpenLocked(track, ex, startPosition);
                }
            }
            finally
            {
                _operationLock.Release();
            }
        });
    }

    private void SetError(string message)
    {
        lock (_snapshotGate)
        {
            _lastError = message;
        }

        UpdateSnapshot(statusOverride: PlaybackStatus.Error, errorMessage: message);
    }

    private void ClearLastError()
    {
        lock (_snapshotGate)
        {
            _lastError = null;
        }
    }

    private void PublishSnapshot()
    {
        string? lastError;
        lock (_snapshotGate)
        {
            lastError = _lastError;
        }

        if (_openingNewSource && _currentTrack is not null)
        {
            // The loaded source (and its Playing state) is still the previous track's.
            UpdateSnapshot(statusOverride: PlaybackStatus.Opening, errorMessage: null);
            return;
        }

        if (_player.Source is null && _currentTrack is not null)
        {
            if (lastError is not null)
            {
                UpdateSnapshot(statusOverride: PlaybackStatus.Error, errorMessage: lastError);
                return;
            }

            UpdateSnapshot(statusOverride: PlaybackStatus.Paused, errorMessage: null, positionOverride: _pendingRestorePosition ?? TimeSpan.Zero);
            return;
        }

        var state = _player.PlaybackSession.PlaybackState switch
        {
            MediaPlaybackState.Opening => PlaybackStatus.Opening,
            MediaPlaybackState.Buffering => PlaybackStatus.Buffering,
            MediaPlaybackState.Playing => PlaybackStatus.Playing,
            MediaPlaybackState.Paused => PlaybackStatus.Paused,
            _ => PlaybackStatus.Stopped
        };

        // After a failure the session drops to None; keep reporting the error until the user
        // opens another track or stops playback.
        if (state == PlaybackStatus.Stopped && lastError is not null)
        {
            UpdateSnapshot(statusOverride: PlaybackStatus.Error, errorMessage: lastError);
            return;
        }

        UpdateSnapshot(statusOverride: state, errorMessage: null);
    }

    private void UpdateSnapshot(PlaybackStatus statusOverride, string? errorMessage, TimeSpan? positionOverride = null)
    {
        var session = _player.PlaybackSession;

        // While a new track opens, the session's length and position are still the previous track's.
        var opening = _openingNewSource;
        var naturalDuration = opening ? TimeSpan.Zero : session.NaturalDuration;
        var duration = naturalDuration > TimeSpan.Zero
            ? naturalDuration
            : (_currentTrack?.Duration ?? TimeSpan.Zero);

        var position = positionOverride ?? (opening ? TimeSpan.Zero : session.Position);

        var next = new PlaybackSnapshot(
            CurrentTrack: _currentTrack,
            Status: statusOverride,
            Position: position,
            Duration: duration,
            Volume: _userVolume,
            IsMuted: _player.IsMuted,
            IsShuffleEnabled: _isShuffleEnabled,
            RepeatMode: _repeatMode,
            CanGoPrevious: _canGoPrevious,
            CanGoNext: _canGoNext,
            ActiveAudioDeviceId: _player.AudioDevice?.Id,
            ErrorMessage: errorMessage);

        // Callbacks arrive on MF worker threads, the position timer and the caller's thread;
        // assign under a lock so readers never see a torn or stale-ordered snapshot.
        lock (_snapshotGate)
        {
            _snapshot = next;
        }

        _telemetry?.OnSnapshot(next);
        SnapshotChanged?.Invoke(this, next);
    }

    private void DisposeActiveMediaLocked()
    {
        try { _activeMediaSource?.Dispose(); } catch { }
        _activeMediaSource = null;

        try { _activeCustomStream?.Dispose(); } catch { }
        _activeCustomStream = null;
    }

    private static void DisposePrewarmed(PrewarmedTrackItem? item)
    {
        if (item is null)
        {
            return;
        }

        try { item.Source.Dispose(); } catch { }
        try { item.CustomStream?.Dispose(); } catch { }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _positionTimer.Dispose();
            _telemetry?.Dispose();
            _player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
            _player.PlaybackSession.NaturalDurationChanged -= OnNaturalDurationChanged;
            _player.MediaOpened -= OnMediaOpened;
            _player.MediaEnded -= OnMediaEnded;
            _player.MediaFailed -= OnMediaFailed;
            if (_subscribedDefaultChanged)
            {
                try
                {
                    MediaDevice.DefaultAudioRenderDeviceChanged -= OnDefaultAudioRenderDeviceChanged;
                }
                catch
                {
                    // Ignore: shutting down.
                }
            }
            ReleaseList();
            _player.Source = null;
            DisposeActiveMediaLocked();
            ClearPrefetchedTrack();
            _player.Dispose();
            Interlocked.Exchange(ref _openCts, null)?.Dispose();
            _operationLock.Dispose();
            _prefetchLock.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
