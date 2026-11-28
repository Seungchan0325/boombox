using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Playback;
using Windows.Media;
using Windows.Media.Playback;

namespace Boombox.Integration;

public sealed class SmtcIntegrationBridge : IDisposable
{
    private readonly AudioPlaybackEngine _engine;
    private readonly IQueueService _queue;
    private readonly SystemMediaTransportControls _smtc;
    private DateTimeOffset _lastTimelinePushUtc;
    private bool _disposed;

    public SmtcIntegrationBridge(AudioPlaybackEngine engine, IQueueService queue)
    {
        _engine = engine;
        _queue = queue;
        _smtc = engine.NativePlayer.SystemMediaTransportControls;

        var cmdMgr = _engine.NativePlayer.CommandManager;
        cmdMgr.IsEnabled = true;
        cmdMgr.NextBehavior.EnablingRule = MediaCommandEnablingRule.Never;
        cmdMgr.PreviousBehavior.EnablingRule = MediaCommandEnablingRule.Never;
        cmdMgr.NextReceived += OnNextReceived;
        cmdMgr.PreviousReceived += OnPreviousReceived;

        _smtc.IsEnabled = true;
        _smtc.IsPlayEnabled = true;
        _smtc.IsPauseEnabled = true;
        _smtc.IsStopEnabled = true;

        _engine.SnapshotChanged += OnSnapshotChanged;
    }

    private void OnNextReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerNextReceivedEventArgs args)
    {
        args.Handled = true;
        _ = _queue.NextAsync();
    }

    private void OnPreviousReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPreviousReceivedEventArgs args)
    {
        args.Handled = true;
        _ = _queue.PreviousAsync();
    }

    private void OnSnapshotChanged(object? sender, PlaybackSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        var cmdMgr = _engine.NativePlayer.CommandManager;
        cmdMgr.NextBehavior.EnablingRule = snapshot.CanGoNext
            ? MediaCommandEnablingRule.Always
            : MediaCommandEnablingRule.Never;
        cmdMgr.PreviousBehavior.EnablingRule = snapshot.CanGoPrevious
            ? MediaCommandEnablingRule.Always
            : MediaCommandEnablingRule.Never;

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
            _engine.NativePlayer.CommandManager.NextReceived -= OnNextReceived;
            _engine.NativePlayer.CommandManager.PreviousReceived -= OnPreviousReceived;
        }
    }
}
