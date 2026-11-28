using Boombox.Core.Models;
using Boombox.Playback;
using Windows.Media;
using Windows.Media.Playback;

namespace Boombox.Integration;

public sealed class SmtcIntegrationBridge : IDisposable
{
    private readonly AudioPlaybackEngine _engine;
    private readonly SystemMediaTransportControls _smtc;
    private DateTimeOffset _lastTimelinePushUtc;
    private bool _disposed;

    public SmtcIntegrationBridge(AudioPlaybackEngine engine)
    {
        _engine = engine;
        _smtc = engine.NativePlayer.SystemMediaTransportControls;

        // Keep CommandManager enabled so MediaPlayer handles play/pause/seek/metadata automatically,
        // while augmenting timeline sync and status responsiveness.
        _engine.NativePlayer.CommandManager.IsEnabled = true;
        _smtc.IsEnabled = true;
        _smtc.IsPlayEnabled = true;
        _smtc.IsPauseEnabled = true;
        _smtc.IsStopEnabled = true;

        _engine.SnapshotChanged += OnSnapshotChanged;
    }

    private void OnSnapshotChanged(object? sender, PlaybackSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        _smtc.PlaybackStatus = snapshot.Status switch
        {
            PlaybackStatus.Playing => MediaPlaybackStatus.Playing,
            PlaybackStatus.Paused => MediaPlaybackStatus.Paused,
            PlaybackStatus.Opening or PlaybackStatus.Buffering => MediaPlaybackStatus.Changing,
            _ => MediaPlaybackStatus.Stopped
        };

        var now = DateTimeOffset.UtcNow;
        if (snapshot.Duration > TimeSpan.Zero &&
            now - _lastTimelinePushUtc >= TimeSpan.FromSeconds(1))
        {
            _lastTimelinePushUtc = now;
            var timeline = new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                MinSeekTime = TimeSpan.Zero,
                EndTime = snapshot.Duration,
                MaxSeekTime = snapshot.Duration,
                Position = snapshot.Position <= snapshot.Duration ? snapshot.Position : snapshot.Duration
            };
            _smtc.UpdateTimelineProperties(timeline);
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _engine.SnapshotChanged -= OnSnapshotChanged;
        }
    }
}
