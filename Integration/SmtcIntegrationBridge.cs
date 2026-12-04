using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Playback;
using Windows.Media;
using Windows.Media.Playback;

namespace Boombox.Integration;

public sealed partial class SmtcIntegrationBridge : IDisposable
{
    private readonly AudioPlaybackEngine _engine;
    private readonly IQueueService _queue;
    private readonly SystemMediaTransportControls _smtc;

    // Snapshots arrive from MF worker threads, the position timer and the UI thread.
    private readonly Lock _gate = new();
    private DateTimeOffset _lastTimelinePushUtc;
    private PlaybackStatus? _lastPushedStatus;
    private TimeSpan _lastPushedPosition;
    private string? _lastPushedVideoId;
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
        cmdMgr.PlayReceived += OnPlayReceived;

        _smtc.IsEnabled = true;
        _smtc.IsPlayEnabled = true;
        _smtc.IsPauseEnabled = true;
        _smtc.IsStopEnabled = true;

        _engine.SnapshotChanged += OnSnapshotChanged;
    }

    private void OnNextReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerNextReceivedEventArgs args)
    {
        args.Handled = true;
        _ = RunQueueCommandAsync("Media key Next", () => _queue.NextAsync());
    }

    private void OnPlayReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPlayReceivedEventArgs args)
    {
        // After a restart the restored track is shown paused but nothing is loaded into the
        // MediaPlayer yet; the default handler would call Play() on an empty player. Let the
        // engine open it (and seek to the saved position).
        if (_engine.NativePlayer.Source is null && _engine.CurrentSnapshot.CurrentTrack is not null)
        {
            args.Handled = true;
            _ = PlayRestoredAsync();
        }
    }

    private Task<bool> RunQueueCommandAsync(string name, Func<Task> command)
        => QueueCommandRunner.RunAsync(
            name,
            command,
            _queue.StateRestored,
            QueueCommandRunner.DefaultRestoreWaitLimit,
            static message =>
            {
                Boombox.Core.DiagLog.Write("Smtc", message);
                Boombox.Core.PerfLog.Write("Smtc", message);
            });

    private async Task PlayRestoredAsync()
    {
        try
        {
            await _engine.PlayAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Boombox.Core.DiagLog.Write("Smtc", $"Media key play failed: {ex.Message}");
        }
    }

    private void OnPreviousReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPreviousReceivedEventArgs args)
    {
        args.Handled = true;
        _ = RunQueueCommandAsync("Media key Previous", () => _queue.PreviousAsync());
    }

    private void OnSnapshotChanged(object? sender, PlaybackSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            ApplySnapshotLocked(snapshot);
        }
    }

    private void ApplySnapshotLocked(PlaybackSnapshot snapshot)
    {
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

        // Position updates are throttled to 1/s, but a pause, resume, seek or track change is
        // pushed immediately; otherwise the OS flyout shows a stale position after it.
        var expectedPosition = _lastPushedStatus == PlaybackStatus.Playing
            ? _lastPushedPosition + (now - _lastTimelinePushUtc)
            : _lastPushedPosition;
        var significantChange =
            snapshot.Status != _lastPushedStatus ||
            !string.Equals(snapshot.CurrentTrack?.VideoId, _lastPushedVideoId, StringComparison.Ordinal) ||
            (snapshot.Position - expectedPosition).Duration() > TimeSpan.FromSeconds(2);

        if (snapshot.Duration > TimeSpan.Zero &&
            (significantChange || now - _lastTimelinePushUtc >= TimeSpan.FromSeconds(1)))
        {
            _lastTimelinePushUtc = now;
            _lastPushedStatus = snapshot.Status;
            _lastPushedPosition = snapshot.Position;
            _lastPushedVideoId = snapshot.CurrentTrack?.VideoId;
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
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _engine.SnapshotChanged -= OnSnapshotChanged;
        try
        {
            _engine.NativePlayer.CommandManager.NextReceived -= OnNextReceived;
            _engine.NativePlayer.CommandManager.PreviousReceived -= OnPreviousReceived;
            _engine.NativePlayer.CommandManager.PlayReceived -= OnPlayReceived;
        }
        catch
        {
            // The player may already be disposed during shutdown.
        }
    }
}
