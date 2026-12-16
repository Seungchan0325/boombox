using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Integration;
using Boombox.Playback;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;

namespace Boombox.ViewModels;

/// <summary>One row of the output-device picker; <see cref="DeviceId"/> null = follow the Windows default.</summary>
public sealed record OutputDeviceOption(string? DeviceId, string DisplayName, bool IsSelected);

public sealed partial class PlayerBarViewModel : ObservableObject
{
    private readonly IAudioPlaybackEngine _playbackEngine;
    private readonly IQueueService _queueService;
    private readonly IInnerTubeWriteClient _writeClient;
    private readonly DispatcherQueue? _dispatcher;
    private readonly UiActivityGate _uiGate;
    private readonly AudioOutputDeviceManager _outputDevices;

    private bool _isUserScrubbing;
    private bool _suppressVolumeWrite;

    [ObservableProperty]
    public partial bool HasTrack { get; set; }

    [ObservableProperty]
    public partial string TrackTitle { get; set; }

    [ObservableProperty]
    public partial string TrackSubtitle { get; set; }

    // Subtitle as runs with artist / album links; rebuilt only when the track's metadata changes.
    [ObservableProperty]
    public partial IReadOnlyList<TextLink> TrackSubtitleRuns { get; set; }

    private Track? _subtitleRunsTrack;

    [ObservableProperty]
    public partial string? ArtworkUrl { get; set; }

    [ObservableProperty]
    public partial string? CurrentTrackVideoId { get; set; }

    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    [ObservableProperty]
    public partial bool IsBuffering { get; set; }

    [ObservableProperty]
    public partial bool IsCurrentTrackLiked { get; set; }

    [ObservableProperty]
    public partial bool IsShuffleEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRepeatActive))]
    public partial RepeatMode RepeatMode { get; set; }

    public bool IsRepeatActive => RepeatMode != RepeatMode.Off;

    [ObservableProperty]
    public partial double PositionSeconds { get; set; }

    [ObservableProperty]
    public partial double DurationSeconds { get; set; }

    [ObservableProperty]
    public partial string PositionText { get; set; }

    [ObservableProperty]
    public partial string DurationText { get; set; }

    [ObservableProperty]
    public partial double VolumePercent { get; set; }

    [ObservableProperty]
    public partial string VolumeText { get; set; }

    [ObservableProperty]
    public partial bool IsMuted { get; set; }

    [ObservableProperty]
    public partial bool CanGoPrevious { get; set; }

    [ObservableProperty]
    public partial bool CanGoNext { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    /// <summary>Data saver is on right now: the player bar shows its indicator.</summary>
    [ObservableProperty]
    public partial bool IsDataSaverActive { get; set; }

    public PlayerBarViewModel(
        IAudioPlaybackEngine playbackEngine,
        IQueueService queueService,
        IInnerTubeWriteClient writeClient,
        UiActivityGate uiGate,
        AudioOutputDeviceManager outputDevices,
        TrackLikeService likeService,
        DataSaverMonitor dataSaver)
    {
        _likeService = likeService;
        _uiGate = uiGate;
        _outputDevices = outputDevices;
        _playbackEngine = playbackEngine;
        _queueService = queueService;
        _writeClient = writeClient;
        _dispatcher = App.CurrentApp.UiDispatcher;

        TrackTitle = Loc.Get("Player_NoTrackTitle");
        TrackSubtitle = Loc.Get("Player_NoTrackSubtitle");
        TrackSubtitleRuns = new[] { new TextLink(TrackSubtitle) };
        DurationSeconds = 1.0;
        PositionText = "0:00";
        DurationText = "0:00";
        VolumePercent = 80.0;
        VolumeText = "80";

        _playbackEngine.SnapshotChanged += OnSnapshotChanged;
        _uiGate.Resumed += OnUiResumed;

        // Both live for the whole process. ActiveChanged comes from any thread (network changes).
        IsDataSaverActive = dataSaver.IsActive;
        dataSaver.ActiveChanged += (_, active) =>
        {
            // _dispatcher is null when this is built before the window (as for snapshots, below).
            if ((_dispatcher ?? App.CurrentApp.UiDispatcher)?.TryEnqueue(() => IsDataSaverActive = active) != true)
            {
                DiagLog.Write("DataSaver", "Player bar not updated: no UI dispatcher");
            }
        };
        ApplySnapshot(_playbackEngine.CurrentSnapshot);

        WeakReferenceMessenger.Default.Register<PlayerBarViewModel, TrackLikeChangedMessage>(
            this,
            static (bar, message) =>
            {
                if (string.Equals(bar.CurrentTrackVideoId, message.VideoId, StringComparison.Ordinal))
                {
                    bar.IsCurrentTrackLiked = message.IsLiked;
                }
            });

        WeakReferenceMessenger.Default.Register<PlayerBarViewModel, TrackDislikeChangedMessage>(
            this,
            static (bar, message) =>
            {
                if (bar._playbackEngine.CurrentSnapshot.CurrentTrack is { } track &&
                    string.Equals(track.VideoId, message.VideoId, StringComparison.Ordinal))
                {
                    bar.IsCurrentTrackDisliked = bar._likeService.IsDisliked(track);
                }
            });
    }

    public bool IsUserScrubbing => _isUserScrubbing;

    public void BeginScrub()
    {
        _isUserScrubbing = true;
    }

    public void PreviewScrub(double seconds)
    {
        if (!_isUserScrubbing)
        {
            return;
        }

        var clamped = Math.Clamp(seconds, 0.0, Math.Max(0.0, DurationSeconds));
        PositionText = UiFormat.FormatTime(TimeSpan.FromSeconds(clamped));
    }

    public async Task CommitScrubAsync(double seconds)
    {
        if (!_isUserScrubbing)
        {
            return;
        }

        _isUserScrubbing = false;
        await SeekToSecondsAsync(seconds);
    }

    public Task SeekToSecondsAsync(double seconds)
    {
        var clamped = Math.Clamp(seconds, 0.0, Math.Max(0.0, DurationSeconds));
        PositionSeconds = clamped;
        PositionText = UiFormat.FormatTime(TimeSpan.FromSeconds(clamped));
        return RunPlaybackActionAsync(() => _playbackEngine.SeekAsync(TimeSpan.FromSeconds(clamped)));
    }

    public void AdjustVolumeByDelta(double deltaPercent)
    {
        var baseVolume = IsMuted && deltaPercent > 0 ? 0.0 : VolumePercent;
        var next = Math.Clamp(Math.Round(baseVolume + deltaPercent), 0.0, 100.0);
        if (IsMuted && next > 0)
        {
            _ = _playbackEngine.SetMutedAsync(false);
        }

        VolumePercent = next;
    }

    /// <summary>
    /// Output devices for the player-bar picker: "follow the Windows default" first, then each endpoint.
    /// Read when the flyout opens, so hot-plugged devices appear without a live subscription.
    /// </summary>
    public IReadOnlyList<OutputDeviceOption> GetOutputDeviceOptions()
    {
        var pinned = _outputDevices.PinnedDeviceId;
        var defaultName = _outputDevices.DefaultDeviceName;
        var options = new List<OutputDeviceOption>
        {
            new(null,
                string.IsNullOrWhiteSpace(defaultName)
                    ? Loc.Get("AudioOutput_FollowDefault")
                    : Loc.Format("AudioOutput_FollowDefaultFormat", defaultName),
                pinned is null)
        };

        foreach (var device in _outputDevices.Devices)
        {
            options.Add(new OutputDeviceOption(
                device.Id,
                device.Name,
                string.Equals(device.Id, pinned, StringComparison.OrdinalIgnoreCase)));
        }

        return options;
    }

    [RelayCommand]
    private Task SelectOutputDeviceAsync(string? deviceId)
        => RunPlaybackActionAsync(() => _outputDevices.SelectDeviceAsync(deviceId));

    [RelayCommand]
    private Task PlayPauseAsync() => RunPlaybackActionAsync(() => _playbackEngine.PlayPauseToggleAsync());

    [RelayCommand]
    private Task PreviousAsync() => RunPlaybackActionAsync(() => _queueService.PreviousAsync());

    [RelayCommand]
    private Task NextAsync() => RunPlaybackActionAsync(() => _queueService.NextAsync());

    /// <summary>
    /// Opening a track can fail (stream resolution, network). An exception escaping an
    /// AsyncRelayCommand is rethrown on the UI thread and ends the app, so report it instead.
    /// </summary>
    private async Task RunPlaybackActionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            DiagLog.Write("Player", $"Playback command failed: {ex.Message}");
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private Task ToggleShuffleAsync() => RunPlaybackActionAsync(() => _queueService.ToggleShuffleAsync());

    [RelayCommand]
    private Task CycleRepeatAsync() => RunPlaybackActionAsync(() => _queueService.CycleRepeatModeAsync());

    /// <summary>For a menu with an item per mode. The queue itself can only switch to the next mode.</summary>
    public Task SetRepeatModeAsync(RepeatMode mode) => RunPlaybackActionAsync(async () =>
    {
        for (var i = 1; i < Enum.GetValues<RepeatMode>().Length && _queueService.RepeatMode != mode; i++)
        {
            await _queueService.CycleRepeatModeAsync();
        }
    });

    private readonly TrackLikeService _likeService;

    [ObservableProperty]
    public partial bool IsCurrentTrackDisliked { get; set; }

    [RelayCommand]
    private async Task ToggleDislikeAsync()
    {
        var videoId = CurrentTrackVideoId;
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return;
        }

        var dislike = !IsCurrentTrackDisliked;
        try
        {
            await _likeService.SetDislikedAsync(videoId, dislike, IsCurrentTrackLiked);
            if (dislike)
            {
                // As on YouTube Music, a dislike skips the track.
                await RunPlaybackActionAsync(() => _queueService.NextAsync());
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = Loc.Format("Player_DislikeFailedFormat", ex.Message);
        }
    }

    [RelayCommand]
    private async Task ToggleLikeAsync()
    {
        var videoId = CurrentTrackVideoId;
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return;
        }

        try
        {
            await _likeService.SetLikedAsync(videoId, !IsCurrentTrackLiked);
        }
        catch (Exception ex)
        {
            ErrorMessage = Loc.Format("Player_LikeFailedFormat", ex.Message);
        }
    }

    [RelayCommand]
    private Task ToggleMuteAsync() => RunPlaybackActionAsync(() => _playbackEngine.SetMutedAsync(!IsMuted));

    [RelayCommand]
    private Task StopAsync() => RunPlaybackActionAsync(() => _playbackEngine.StopAsync());

    partial void OnVolumePercentChanged(double value)
    {
        UpdateVolumeText();
        if (_suppressVolumeWrite)
        {
            return;
        }

        var normalized = Math.Clamp(value / 100.0, 0.0, 1.0);
        if (IsMuted && normalized > 0)
        {
            _ = _playbackEngine.SetMutedAsync(false);
        }

        _ = _playbackEngine.SetVolumeAsync(normalized);
    }

    partial void OnIsMutedChanged(bool value)
    {
        UpdateVolumeText();
    }

    private void UpdateVolumeText()
    {
        VolumeText = IsMuted
            ? "0"
            : ((int)Math.Round(Math.Clamp(VolumePercent, 0.0, 100.0))).ToString();
    }

    private void OnUiResumed(object? sender, EventArgs e)
        => OnSnapshotChanged(this, _playbackEngine.CurrentSnapshot);

    private void OnSnapshotChanged(object? sender, PlaybackSnapshot snapshot)
    {
        if (!_uiGate.IsUiActive)
        {
            // Hidden in the tray: zero UI-thread wakeups; OnUiResumed applies the latest snapshot.
            return;
        }

        var dispatcher = _dispatcher ?? App.CurrentApp.UiDispatcher;
        if (dispatcher is not null && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(() => ApplySnapshot(snapshot));
            return;
        }

        ApplySnapshot(snapshot);
    }

    private void UpdateSubtitleRuns(Track? track)
    {
        var unchanged = track is null
            ? _subtitleRunsTrack is null && TrackSubtitleRuns is not null
            : _subtitleRunsTrack is not null &&
              string.Equals(track.VideoId, _subtitleRunsTrack.VideoId, StringComparison.Ordinal) &&
              ReferenceEquals(track.Artists, _subtitleRunsTrack.Artists) &&
              Equals(track.Album, _subtitleRunsTrack.Album);
        if (unchanged)
        {
            return;
        }

        _subtitleRunsTrack = track;
        TrackSubtitleRuns = track is not null
            ? TrackItemViewModel.BuildTrackMetaRuns(track)
            : new[] { new TextLink(TrackSubtitle) };
    }

    private void ApplySnapshot(PlaybackSnapshot snapshot)
    {
        var track = snapshot.CurrentTrack;
        HasTrack = track is not null;
        CurrentTrackVideoId = track?.VideoId;
        TrackTitle = track?.Title ?? Loc.Get("Player_NoTrackTitle");
        TrackSubtitle = track is not null
            ? UiFormat.JoinTrackMeta(track)
            : Loc.Get("Player_NoTrackSubtitle");
        UpdateSubtitleRuns(track);
        ArtworkUrl = track?.ThumbnailUrl;
        IsCurrentTrackLiked = track?.IsLiked ?? false;
        IsCurrentTrackDisliked = track is not null && _likeService.IsDisliked(track);

        IsPlaying = snapshot.Status == PlaybackStatus.Playing;
        IsBuffering = snapshot.Status is PlaybackStatus.Opening or PlaybackStatus.Buffering;
        IsMuted = snapshot.IsMuted;
        IsShuffleEnabled = snapshot.IsShuffleEnabled;
        RepeatMode = snapshot.RepeatMode;
        CanGoPrevious = snapshot.CanGoPrevious;
        CanGoNext = snapshot.CanGoNext;
        ErrorMessage = snapshot.ErrorMessage;

        // The seek sliders bind Maximum to DurationSeconds and Value to PositionSeconds: change them
        // in the order that never makes a slider clamp its value (see SeekSliderPolicy).
        var durationSeconds = Math.Max(1.0, snapshot.Duration.TotalSeconds);
        var clampedPos = Math.Clamp(snapshot.Position.TotalSeconds, 0.0, durationSeconds);
        var positionFirst = !_isUserScrubbing &&
            SeekSliderPolicy.SetPositionBeforeDuration(clampedPos, DurationSeconds);
        if (positionFirst)
        {
            PositionSeconds = clampedPos;
        }

        DurationSeconds = durationSeconds;
        DurationText = UiFormat.FormatTime(snapshot.Duration);

        if (!_isUserScrubbing)
        {
            if (!positionFirst)
            {
                PositionSeconds = clampedPos;
            }

            PositionText = UiFormat.FormatTime(snapshot.Position);
        }

        var incomingVolume = Math.Round(Math.Clamp(snapshot.Volume, 0.0, 1.0) * 100.0, 1);
        if (Math.Abs(VolumePercent - incomingVolume) >= 0.5)
        {
            _suppressVolumeWrite = true;
            try
            {
                VolumePercent = incomingVolume;
            }
            finally
            {
                _suppressVolumeWrite = false;
            }
        }

        UpdateVolumeText();
    }
}
