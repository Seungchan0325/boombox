using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace Boombox.Playback;

public sealed class AudioPlaybackEngine : IAudioPlaybackEngine
{
    private readonly IStreamResolver _streamResolver;
    private readonly HttpClient _streamHttpClient;
    private readonly CodecCapabilityProbe _codecProbe;
    private readonly MediaPlayer _player;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly Timer _positionTimer;

    private Track? _currentTrack;
    private ResolvedAudioStream? _currentStream;
    private MediaSource? _activeMediaSource;
    private CachingRandomAccessStream? _activeCustomStream;
    private double _userVolume = 0.8;
    private bool _normalizationEnabled = true;
    private AudioQuality _streamingQuality = AudioQuality.High;
    private CodecPreference _codecPreference = CodecPreference.OpusFirst;
    private PlaybackSnapshot _snapshot = PlaybackSnapshot.Empty;
    private DateTimeOffset? _playingStartedUtc;
    private int _opusRetryAttempted;
    private int _mp4FallbackStage;
    private int _disposed;

    public AudioPlaybackEngine(
        IStreamResolver streamResolver,
        HttpClient streamHttpClient,
        CodecCapabilityProbe codecProbe)
    {
        _streamResolver = streamResolver;
        _streamHttpClient = streamHttpClient;
        _codecProbe = codecProbe;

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
    public ResolvedAudioStream? CurrentResolvedStream => _currentStream;
    public event EventHandler<PlaybackSnapshot>? SnapshotChanged;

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

    public async Task PlayTrackAsync(Track track, CancellationToken cancellationToken = default)
    {
        await _codecProbe.ProbeAsync(cancellationToken).ConfigureAwait(false);
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _currentTrack = track;
            _opusRetryAttempted = 0;
            _mp4FallbackStage = 0;
            UpdateSnapshot(statusOverride: PlaybackStatus.Opening, errorMessage: null);

            await OpenAndPlayLockedAsync(
                track,
                forceRefresh: false,
                codecPreferenceOverride: null,
                bypassCustomStream: false,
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

    public Task PlayPauseToggleAsync(CancellationToken cancellationToken = default)
    {
        if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            _player.Pause();
        }
        else if (_currentTrack is not null)
        {
            _player.Play();
        }

        PublishSnapshot();
        return Task.CompletedTask;
    }

    public Task PlayAsync(CancellationToken cancellationToken = default)
    {
        if (_currentTrack is not null)
        {
            _player.Play();
            PublishSnapshot();
        }

        return Task.CompletedTask;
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
            _player.Pause();
            _player.Source = null;
            DisposeActiveMediaLocked();
            _currentTrack = null;
            _currentStream = null;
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

        var deviceInfo = await Windows.Devices.Enumeration.DeviceInformation
            .CreateFromIdAsync(deviceId)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);

        _player.AudioDevice = deviceInfo;
        PublishSnapshot();
    }

    private async Task OpenAndPlayLockedAsync(
        Track track,
        bool forceRefresh,
        CodecPreference? codecPreferenceOverride = null,
        bool bypassCustomStream = false,
        CancellationToken cancellationToken = default)
    {
        var effectiveCodecPreference = codecPreferenceOverride ?? _codecPreference;
        var resolved = await _streamResolver.ResolveAsync(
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

        _player.Pause();
        _player.Source = null;
        DisposeActiveMediaLocked();

        _currentStream = resolved;
        _playingStartedUtc = null;
        ApplyVolume();

        MediaSource source;
        if (resolved.Source is LocalFileStreamSource localFile)
        {
            var file = await Windows.Storage.StorageFile
                .GetFileFromPathAsync(localFile.FilePath)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);
            source = MediaSource.CreateFromStorageFile(file);
        }
        else if (!bypassCustomStream && resolved.Source is DirectHttpStreamSource httpSource && resolved.ContentLength > 0)
        {
            var customStream = new CachingRandomAccessStream(
                resolved,
                _streamHttpClient,
                _streamResolver,
                _streamingQuality,
                effectiveCodecPreference);

            _activeCustomStream = customStream;
            source = MediaSource.CreateFromStream(customStream, resolved.MimeType);
        }
        else if (resolved.Source is DirectHttpStreamSource fallbackHttp)
        {
            source = MediaSource.CreateFromUri(fallbackHttp.Url);
        }
        else
        {
            throw new NotSupportedException($"Unsupported stream source type: {resolved.Source.GetType().Name}");
        }

        _activeMediaSource = source;
        var item = new MediaPlaybackItem(source)
        {
            AutoLoadedDisplayProperties = AutoLoadedDisplayPropertyKind.None
        };

        ApplyDisplayProperties(item, track);
        _player.Source = item;
        _player.Play();
        PublishSnapshot();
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
        PublishSnapshot();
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

        UpdateSnapshot(statusOverride: PlaybackStatus.Stopped, errorMessage: null);
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        Boombox.Core.DiagLog.Write("Player", $"MediaFailed: {args.Error} hr=0x{args.ExtendedErrorCode?.HResult:X8} msg={args.ErrorMessage}");
        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);

        // Automatic fallback: if WebM/Opus fails with SourceNotSupported, disable Opus for session and retry AAC.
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

        var message = !string.IsNullOrWhiteSpace(args.ErrorMessage)
            ? $"{args.Error}: {args.ErrorMessage}"
            : $"{args.Error} (0x{args.ExtendedErrorCode?.HResult:X8})";

        UpdateSnapshot(statusOverride: PlaybackStatus.Error, errorMessage: message);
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

    private void UpdateSnapshot(PlaybackStatus statusOverride, string? errorMessage)
    {
        var session = _player.PlaybackSession;
        var naturalDuration = session.NaturalDuration;
        var duration = naturalDuration > TimeSpan.Zero
            ? naturalDuration
            : (_currentTrack?.Duration ?? TimeSpan.Zero);

        var next = new PlaybackSnapshot(
            CurrentTrack: _currentTrack,
            Status: statusOverride,
            Position: session.Position,
            Duration: duration,
            Volume: _userVolume,
            IsMuted: _player.IsMuted,
            IsShuffleEnabled: false,
            RepeatMode: RepeatMode.Off,
            CanGoPrevious: false,
            CanGoNext: false,
            ActiveAudioDeviceId: _player.AudioDevice?.Id,
            ErrorMessage: errorMessage);

        _snapshot = next;
        SnapshotChanged?.Invoke(this, next);
    }

    private void DisposeActiveMediaLocked()
    {
        try { _activeMediaSource?.Dispose(); } catch { }
        _activeMediaSource = null;

        try { _activeCustomStream?.Dispose(); } catch { }
        _activeCustomStream = null;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _positionTimer.Dispose();
            _player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
            _player.PlaybackSession.NaturalDurationChanged -= OnNaturalDurationChanged;
            _player.MediaOpened -= OnMediaOpened;
            _player.MediaEnded -= OnMediaEnded;
            _player.MediaFailed -= OnMediaFailed;
            _player.Source = null;
            DisposeActiveMediaLocked();
            _player.Dispose();
            _operationLock.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
