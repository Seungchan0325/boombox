using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Microsoft.UI.Dispatching;
using Windows.UI.ViewManagement;

namespace Boombox.Integration;

/// <summary>What the shell integration asks of the main window besides tray hide/show.</summary>
public interface IShellCommandTarget
{
    bool IsMiniPlayer { get; }

    /// <summary>False while signed out: there's nothing for the mini player to show.</summary>
    bool CanUseMiniPlayer { get; }
    void ToggleMiniPlayer();
    void QuitApplication();
}

/// <summary>
/// Wires the Win32 shell surfaces (tray icon, thumbnail toolbar) to playback. Playback events arrive
/// on MTA threads; shell calls are made on the UI thread, but only while they have something to show:
/// the thumbnail toolbar is skipped while hidden, and the tray tooltip is coalesced per track/state.
/// </summary>
public sealed partial class WindowsShellIntegration : IDisposable
{
    private readonly IAudioPlaybackEngine _engine;
    private readonly IQueueService _queue;
    private readonly IdleMemoryController _idle;
    private readonly DispatcherQueue _dispatcher;
    private readonly IShellCommandTarget _commands;
    private readonly WindowSubclassHost _subclass;
    private readonly TrayIconService _tray;
    private readonly TaskbarThumbnailService _thumbBar;
    private readonly UISettings _uiSettings = new();

    private ThumbBarState _lastThumbState;
    private string? _lastTooltip;
    private int _shellUpdateQueued;

    public WindowsShellIntegration(
        nint hwnd,
        DispatcherQueue dispatcher,
        IAudioPlaybackEngine engine,
        IQueueService queue,
        IdleMemoryController idle,
        IShellCommandTarget commands)
    {
        _dispatcher = dispatcher;
        _engine = engine;
        _queue = queue;
        _idle = idle;
        _commands = commands;

        _subclass = new WindowSubclassHost(hwnd);
        _tray = new TrayIconService(_subclass, BuildMenuState);
        _thumbBar = new TaskbarThumbnailService(_subclass);

        _tray.Activated += OnTrayActivated;
        _tray.CommandInvoked += OnTrayCommand;
        _thumbBar.ButtonClicked += OnThumbBarButtonClicked;
        _idle.StateChanged += OnLifecycleChanged;
        _engine.SnapshotChanged += OnSnapshotChanged;
        _uiSettings.ColorValuesChanged += OnColorValuesChanged;

        _tray.Show();
        PushShellState();
    }

    private TrayMenuState BuildMenuState()
    {
        var snapshot = _engine.CurrentSnapshot;
        return new TrayMenuState(
            ShellTextFormat.BuildMenuHeader(snapshot.CurrentTrack, Loc.Get("Shell_NoTrack")),
            snapshot.CurrentTrack is not null,
            snapshot.Status is PlaybackStatus.Playing or PlaybackStatus.Buffering or PlaybackStatus.Opening,
            _queue.CanGoPrevious || snapshot.CanGoPrevious,
            _queue.CanGoNext || snapshot.CanGoNext,
            _commands.IsMiniPlayer,
            WindowLifecyclePolicy.IsMiniPlayerItemEnabled(_commands.IsMiniPlayer, _commands.CanUseMiniPlayer));
    }

    private void OnTrayActivated(object? sender, EventArgs e)
    {
        if (_idle.IsHiddenInTray)
        {
            _idle.RestoreFromTray();
        }
        else
        {
            _idle.EnterTrayStage1();
        }
    }

    private void OnTrayCommand(object? sender, TrayCommand command)
    {
        switch (command)
        {
            case TrayCommand.PlayPause:
                _ = _engine.PlayPauseToggleAsync();
                break;
            case TrayCommand.Previous:
                _ = _queue.PreviousAsync();
                break;
            case TrayCommand.Next:
                _ = _queue.NextAsync();
                break;
            case TrayCommand.ToggleMiniPlayer:
                _idle.RestoreFromTray();
                _commands.ToggleMiniPlayer();
                break;
            case TrayCommand.OpenWindow:
                _idle.RestoreFromTray();
                break;
            case TrayCommand.Quit:
                _commands.QuitApplication();
                break;
        }
    }

    private void OnThumbBarButtonClicked(object? sender, ThumbBarButton button)
    {
        switch (button)
        {
            case ThumbBarButton.Previous:
                _ = _queue.PreviousAsync();
                break;
            case ThumbBarButton.PlayPause:
                _ = _engine.PlayPauseToggleAsync();
                break;
            case ThumbBarButton.Next:
                _ = _queue.NextAsync();
                break;
        }
    }

    private void OnLifecycleChanged(object? sender, WindowLifecycleState state)
    {
        if (state != WindowLifecycleState.Active)
        {
            // The taskbar button is gone while hidden; TaskbarButtonCreated re-arms updates on show.
            _thumbBar.SuspendUpdates();
        }
        else
        {
            _lastThumbState = default;
            PushShellState();
        }
    }

    private void OnSnapshotChanged(object? sender, PlaybackSnapshot snapshot)
    {
        // Position ticks arrive several times a second; only queue UI work when something we show changed.
        var thumbState = BuildThumbState(snapshot);
        var tooltip = ShellTextFormat.BuildTrayTooltip(snapshot.CurrentTrack, thumbState.IsPlaying);
        var thumbChanged = !_idle.IsHiddenInTray && thumbState != _lastThumbState;
        var tooltipChanged = !string.Equals(tooltip, _lastTooltip, StringComparison.Ordinal);
        if (!thumbChanged && !tooltipChanged)
        {
            return;
        }

        if (Interlocked.Exchange(ref _shellUpdateQueued, 1) == 0)
        {
            _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                Volatile.Write(ref _shellUpdateQueued, 0);
                PushShellState();
            });
        }
    }

    private void PushShellState()
    {
        var snapshot = _engine.CurrentSnapshot;
        var thumbState = BuildThumbState(snapshot);
        if (thumbState != _lastThumbState)
        {
            _lastThumbState = thumbState;
            _thumbBar.Update(thumbState);
        }

        var tooltip = ShellTextFormat.BuildTrayTooltip(snapshot.CurrentTrack, thumbState.IsPlaying);
        if (!string.Equals(tooltip, _lastTooltip, StringComparison.Ordinal))
        {
            _lastTooltip = tooltip;
            _tray.SetTooltip(tooltip);
        }
    }

    private ThumbBarState BuildThumbState(PlaybackSnapshot snapshot) => new(
        snapshot.CurrentTrack is not null,
        snapshot.Status is PlaybackStatus.Playing or PlaybackStatus.Buffering or PlaybackStatus.Opening,
        snapshot.CanGoPrevious || _queue.CanGoPrevious,
        snapshot.CanGoNext || _queue.CanGoNext);

    private void OnColorValuesChanged(UISettings sender, object args)
        => _dispatcher.TryEnqueue(_thumbBar.RefreshTheme);

    public void Dispose()
    {
        _engine.SnapshotChanged -= OnSnapshotChanged;
        _idle.StateChanged -= OnLifecycleChanged;
        _uiSettings.ColorValuesChanged -= OnColorValuesChanged;
        _tray.Activated -= OnTrayActivated;
        _tray.CommandInvoked -= OnTrayCommand;
        _thumbBar.ButtonClicked -= OnThumbBarButtonClicked;

        _thumbBar.Dispose();
        _tray.Dispose();
        _subclass.Dispose();
        DiagLog.Write("Shell", "Shell integration disposed");
    }
}
