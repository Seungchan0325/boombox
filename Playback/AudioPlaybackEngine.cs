using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.InnerTube.Telemetry;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace Boombox.Playback;

public sealed class AudioPlaybackEngine : IAudioPlaybackEngine
{
    private sealed record PrewarmedTrackItem(
        string VideoId,
        ResolvedAudioStream Stream,
        MediaSource Source,
        MediaPlaybackItem Item,
        CachingRandomAccessStream? CustomStream);

    private readonly IStreamResolver _streamResolver;
    private readonly HttpClient _streamHttpClient;
    private readonly CodecCapabilityProbe _codecProbe;
    private readonly PlaybackTelemetryReporter? _telemetry;
    private readonly MediaPlayer _player;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly SemaphoreSlim _prefetchLock = new(1, 1);
    private readonly Timer _positionTimer;

    private Track? _currentTrack;
    private ResolvedAudioStream? _currentStream;
    private MediaSource? _activeMediaSource;
    private CachingRandomAccessStream? _activeCustomStream;
    private PrewarmedTrackItem? _prewarmedNext;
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
    private DateTimeOffset? _playingStartedUtc;
    private int _opusRetryAttempted;
    private int _mp4FallbackStage;
    private int _disposed;

    public AudioPlaybackEngine(
        IStreamResolver streamResolver,
        HttpClient streamHttpClient,
        CodecCapabilityProbe codecProbe,
        PlaybackTelemetryReporter? telemetry = null)
    {
        _streamResolver = streamResolver;
        _streamHttpClient = streamHttpClient;
        _codecProbe = codecProbe;
        _telemetry = telemetry;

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

        _positionTimer = new Timer(_ => PublishSnapshot(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public MediaPlayer NativePlayer => _player;
    public PlaybackSnapshot CurrentSnapshot => _snapshot;

    public TimeSpan CurrentPosition
    {
        get
        {
            if (_player.Source is null)
            {
                return _snapshot.Position;
            }

            try
            {
                return _player.PlaybackSession.Position;
            }
            catch
            {
                return _snapshot.Position;
            }
        }
    }
    public ResolvedAudioStream? CurrentResolvedStream => _currentStream;
    public event EventHandler<PlaybackSnapshot>? SnapshotChanged;
    public event EventHandler? TrackEnded;

    /// <summary>
    /// The pinned output device vanished mid-stream (<c>AUDCLNT_E_DEVICE_INVALIDATED</c> /
    /// <c>MF_E_AUDIO_PLAYBACK_DEVICE_INVALIDATED</c>). The engine has already reset its pipeline to a
    /// paused state at the last position on the system default device (02-native-playback.md §5.1.3).
    /// </summary>
    public event EventHandler? AudioDeviceInvalidated;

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
                return;
            }

            await _codecProbe.ProbeAsync(cancellationToken).ConfigureAwait(false);
            var resolved = await _streamResolver.ResolveAsync(
                nextTrack.VideoId,
                _streamingQuality,
                _codecPreference,
                exactItag: null,
                forceRefresh: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (resolved.Source is SabrUmpStreamSource)
            {
                return;
            }

            var (source, customStream) = await CreateMediaSourceAsync(resolved, _codecPreference, bypassCustomStream: false, cancellationToken).ConfigureAwait(false);
            var item = new MediaPlaybackItem(source)
            {
                AutoLoadedDisplayProperties = AutoLoadedDisplayPropertyKind.None
            };
            ApplyDisplayProperties(item, nextTrack);

            var old = Interlocked.Exchange(ref _prewarmedNext, new PrewarmedTrackItem(nextTrack.VideoId, resolved, source, item, customStream));
            DisposePrewarmed(old);
            Boombox.Core.DiagLog.Write("Player", $"Pre-warmed next track '{nextTrack.Title}' (itag={resolved.Itag})");
        }
        catch
        {
            // Non-fatal prefetch error; playback will resolve normally on transition.
        }
        finally
        {
            _prefetchLock.Release();
        }
    }

    public void ClearPrefetchedTrack()
    {
        var old = Interlocked.Exchange(ref _prewarmedNext, null);
        DisposePrewarmed(old);
    }

    public async Task PlayTrackAsync(Track track, CancellationToken cancellationToken = default)
    {
        await _codecProbe.ProbeAsync(cancellationToken).ConfigureAwait(false);
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _currentTrack = track;
            _pendingRestorePosition = null;
            _opusRetryAttempted = 0;
            _mp4FallbackStage = 0;
            UpdateSnapshot(statusOverride: PlaybackStatus.Opening, errorMessage: null);

            await OpenAndPlayLockedAsync(
                track,
                forceRefresh: false,
                codecPreferenceOverride: null,
                bypassCustomStream: false,
                startPosition: null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            UpdateSnapshot(statusOverride: PlaybackStatus.Error, errorMessage: ex.Message);
            throw;
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async Task PlayPauseToggleAsync(CancellationToken cancellationToken = default)
    {
        if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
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

        // If restored from disk in paused state with no loaded MediaSource yet, open and seek now.
        if (_player.Source is null)
        {
            var restorePos = _pendingRestorePosition;
            _pendingRestorePosition = null;
            await _codecProbe.ProbeAsync(cancellationToken).ConfigureAwait(false);
            await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_currentTrack is { } track && _player.Source is null)
                {
                    UpdateSnapshot(statusOverride: PlaybackStatus.Opening, errorMessage: null);
                    await OpenAndPlayLockedAsync(
                        track,
                        forceRefresh: false,
                        codecPreferenceOverride: null,
                        bypassCustomStream: false,
                        startPosition: restorePos,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // Same as PlayTrackAsync: leave "Opening" so the UI stops showing a spinner.
                UpdateSnapshot(statusOverride: PlaybackStatus.Error, errorMessage: ex.Message);
                throw;
            }
            finally
            {
                _operationLock.Release();
            }

            return;
        }

        _player.Play();
        PublishSnapshot();
    }

    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        _player.Pause();
        PublishSnapshot();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _telemetry?.CompleteCurrentSession();
            _player.Pause();
            _player.Source = null;
            DisposeActiveMediaLocked();
            ClearPrefetchedTrack();
            _currentTrack = null;
            _currentStream = null;
            _pendingRestorePosition = null;
            _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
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

    private async Task OpenAndPlayLockedAsync(
        Track track,
        bool forceRefresh,
        CodecPreference? codecPreferenceOverride = null,
        bool bypassCustomStream = false,
        TimeSpan? startPosition = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveCodecPreference = codecPreferenceOverride ?? _codecPreference;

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
            resolved = await _streamResolver.ResolveAsync(
                track.VideoId,
                _streamingQuality,
                effectiveCodecPreference,
                exactItag: null,
                forceRefresh: forceRefresh,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (resolved.Source is SabrUmpStreamSource)
            {
                throw new NotSupportedException(
                    "YouTube returned a SABR-only stream without direct adaptive URL. Try refreshing PO Token or updating stream strategy.");
            }

            (source, customStream) = await CreateMediaSourceAsync(resolved, effectiveCodecPreference, bypassCustomStream, cancellationToken).ConfigureAwait(false);
            item = new MediaPlaybackItem(source)
            {
                AutoLoadedDisplayProperties = AutoLoadedDisplayPropertyKind.None
            };
            ApplyDisplayProperties(item, track);
        }

        _player.Pause();
        _player.Source = null;
        DisposeActiveMediaLocked();

        _currentStream = resolved;
        _activeMediaSource = source;
        _activeCustomStream = customStream;
        _playingStartedUtc = null;
        _pendingRestorePosition = startPosition;
        ApplyVolume();

        _telemetry?.StartTrackSession(track, resolved);

        _player.Source = item;
        _player.Play();
        PublishSnapshot();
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
                effectiveCodecPreference);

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
        var item = sender.Source as MediaPlaybackItem;
        Boombox.Core.DiagLog.Write(
            "Player",
            $"MediaOpened: dur={sender.PlaybackSession.NaturalDuration} canSeek={sender.PlaybackSession.CanSeek} audioTracks={item?.AudioTracks.Count ?? -1} vol={sender.Volume:F2} muted={sender.IsMuted} dev={sender.AudioDevice?.Name ?? "(default)"}");

        StampCurrentTrackDuration(sender.PlaybackSession.NaturalDuration);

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
        if (naturalDuration > TimeSpan.Zero && _currentTrack is { } track && track.Duration <= TimeSpan.Zero)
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

        // Windows Media Foundation's inbox MP4 source can open YouTube's fragmented ftypdash (itag 141/140)
        // streams and immediately jump to EOF in <1.5s without decoding audio. Detect and recover cleanly.
        if (_currentStream is { MimeType: var mime } &&
            mime.Contains("mp4", StringComparison.OrdinalIgnoreCase) &&
            naturalDuration >= TimeSpan.FromSeconds(10) &&
            elapsed < TimeSpan.FromSeconds(1.5) &&
            _currentTrack is { } track)
        {
            var stage = Interlocked.Increment(ref _mp4FallbackStage);
            if (stage == 1 && _codecProbe.IsOpusSupported)
            {
                Boombox.Core.DiagLog.Write("Player", "Detected ftypdash instant-EOF on audio/mp4; retrying with OpusFirst.");
                RetryPlaybackAsync(track, CodecPreference.OpusFirst, bypassCustomStream: false);
                return;
            }

            if (stage == 1 && _activeCustomStream is not null)
            {
                Boombox.Core.DiagLog.Write("Player", "Detected ftypdash instant-EOF on audio/mp4 without Opus; retrying via direct URI.");
                RetryPlaybackAsync(track, codecPreferenceOverride: null, bypassCustomStream: true);
                return;
            }

            UpdateSnapshot(
                statusOverride: PlaybackStatus.Error,
                errorMessage: "Windows 기본 MP4 디코더가 YouTube 분할 스트림(ftypdash)을 재생하지 못했습니다. Microsoft Store에서 'Web Media Extensions'를 설치하면 고음질 Opus(256kbps)로 재생할 수 있습니다.");
            return;
        }

        _telemetry?.CompleteCurrentSession();
        UpdateSnapshot(statusOverride: PlaybackStatus.Stopped, errorMessage: null);
        TrackEnded?.Invoke(this, EventArgs.Empty);
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        Boombox.Core.DiagLog.Write("Player", $"MediaFailed: {args.Error} hr=0x{args.ExtendedErrorCode?.HResult:X8} msg={args.ErrorMessage}");
        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);

        if (args.Error == MediaPlayerError.SourceNotSupported &&
            _currentStream is { MimeType: var mime } &&
            mime.Contains("webm", StringComparison.OrdinalIgnoreCase) &&
            _currentTrack is { } track &&
            Interlocked.Exchange(ref _opusRetryAttempted, 1) == 0)
        {
            _codecProbe.DisableOpusForSession();
            RetryPlaybackAsync(track, CodecPreference.AacFirst, bypassCustomStream: false);
            return;
        }

        if (args.ExtendedErrorCode is { } error &&
            AudioDeviceRecoveryPolicy.IsDeviceInvalidatedHResult(error.HResult) &&
            _currentTrack is { } lostTrack)
        {
            ResetPipelineAfterDeviceLoss(lostTrack);
            return;
        }

        var message = !string.IsNullOrWhiteSpace(args.ErrorMessage)
            ? $"{args.Error}: {args.ErrorMessage}"
            : $"{args.Error} (0x{args.ExtendedErrorCode?.HResult:X8})";

        UpdateSnapshot(statusOverride: PlaybackStatus.Error, errorMessage: message);
    }

    /// <summary>
    /// The WASAPI session died with the device: drop the broken source, fall back to the default
    /// device and park the track paused at its last position. The next Play re-opens and seeks.
    /// </summary>
    private void ResetPipelineAfterDeviceLoss(Track track)
    {
        var position = _snapshot.Position;
        _ = Task.Run(async () =>
        {
            await _operationLock.WaitAsync().ConfigureAwait(false);
            try
            {
                _player.AudioDevice = null;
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

            AudioDeviceInvalidated?.Invoke(this, EventArgs.Empty);
        });
    }

    private void RetryPlaybackAsync(Track track, CodecPreference? codecPreferenceOverride, bool bypassCustomStream)
    {
        _ = Task.Run(async () =>
        {
            await _operationLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await OpenAndPlayLockedAsync(
                    track,
                    forceRefresh: false,
                    codecPreferenceOverride: codecPreferenceOverride,
                    bypassCustomStream: bypassCustomStream,
                    startPosition: null,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                UpdateSnapshot(statusOverride: PlaybackStatus.Error, errorMessage: ex.Message);
            }
            finally
            {
                _operationLock.Release();
            }
        });
    }

    private void PublishSnapshot()
    {
        if (_player.Source is null && _currentTrack is not null)
        {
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

        UpdateSnapshot(statusOverride: state, errorMessage: null);
    }

    private void UpdateSnapshot(PlaybackStatus statusOverride, string? errorMessage, TimeSpan? positionOverride = null)
    {
        var session = _player.PlaybackSession;
        var naturalDuration = session.NaturalDuration;
        var duration = naturalDuration > TimeSpan.Zero
            ? naturalDuration
            : (_currentTrack?.Duration ?? TimeSpan.Zero);

        var position = positionOverride ?? session.Position;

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

        _snapshot = next;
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
            _player.Source = null;
            DisposeActiveMediaLocked();
            ClearPrefetchedTrack();
            _player.Dispose();
            _operationLock.Dispose();
            _prefetchLock.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
