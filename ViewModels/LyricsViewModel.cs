using System.Collections.ObjectModel;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.InnerTube.Lyrics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;

namespace Boombox.ViewModels;

public enum LyricsViewState
{
    Idle,
    Loading,
    Synced,
    Plain,
    Instrumental,
    NotFound,
    Error
}

public sealed partial class LyricLineViewModel : ObservableObject
{
    /// <param name="end">When the next line starts; null for the last line.</param>
    public LyricLineViewModel(int index, SyncedLyricLine line, TimeSpan? end)
    {
        Index = index;
        Timestamp = line.Timestamp;
        // Blank LRC lines mark instrumental breaks.
        IsBreak = string.IsNullOrWhiteSpace(line.Text);
        Text = IsBreak ? "♪" : line.Text;
        BreakDuration = IsBreak && end is { } next ? next - Timestamp : TimeSpan.Zero;
    }

    public int Index { get; }
    public TimeSpan Timestamp { get; }
    public string Text { get; }
    public bool IsBreak { get; }

    /// <summary>Zero for sung lines, and for a break that lasts until the end of the song.</summary>
    public TimeSpan BreakDuration { get; }

    /// <summary>Shorter breaks are just a pause between two lines.</summary>
    public bool ShowsBreakDots => BreakDuration >= LyricsTimeline.MinBreak;

    [ObservableProperty]
    public partial bool IsActive { get; set; }
}

/// <summary>
/// Lyrics for the current track, shared by the right panel, the full-screen now-playing view and the
/// mini player. Lyrics are fetched only while one of those views is attached, and the 50 ms
/// line-follow timer runs only while attached, synced, playing and with the window visible.
/// </summary>
public sealed partial class LyricsViewModel : ObservableObject
{
    private static readonly TimeSpan FollowInterval = TimeSpan.FromMilliseconds(50);

    // Lines take a moment to move into place, so start slightly early.
    private static readonly TimeSpan LineLead = TimeSpan.FromMilliseconds(200);

    private readonly IAudioPlaybackEngine _engine;
    private readonly ILyricsService _lyricsService;
    private readonly UiActivityGate _uiGate;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _followTimer;
    private IReadOnlyList<SyncedLyricLine> _syncedLines = [];
    private string? _loadedVideoId;
    private string? _snapshotVideoId;
    private bool _isPlaying;

    // Set while the lookup waits for a track without a known length to open (see LoadCurrentAsync).
    // Read on the playback thread.
    private volatile bool _awaitingLength;
    private int _attachedViews;
    private int _loadGeneration;

    public ObservableCollection<LyricLineViewModel> Lines { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoading))]
    [NotifyPropertyChangedFor(nameof(HasSyncedLines))]
    [NotifyPropertyChangedFor(nameof(HasPlainText))]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    [NotifyPropertyChangedFor(nameof(CanRetry))]
    [NotifyPropertyChangedFor(nameof(ShowsStatusPanel))]
    public partial LyricsViewState State { get; set; }

    [ObservableProperty]
    public partial string? PlainText { get; set; }

    [ObservableProperty]
    public partial string? AttributionText { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentLine))]
    public partial string? CurrentLineText { get; set; }

    [ObservableProperty]
    public partial int ActiveLineIndex { get; set; }

    /// <summary>The song is playing and its lines are being followed.</summary>
    [ObservableProperty]
    public partial bool IsFollowing { get; set; }

    public bool IsLoading => State == LyricsViewState.Loading;
    public bool HasSyncedLines => State == LyricsViewState.Synced;
    public bool HasPlainText => State == LyricsViewState.Plain;
    public bool HasStatus => State is LyricsViewState.Idle or LyricsViewState.Instrumental or LyricsViewState.NotFound or LyricsViewState.Error;
    public bool CanRetry => State is LyricsViewState.NotFound or LyricsViewState.Error;
    public bool HasCurrentLine => !string.IsNullOrWhiteSpace(CurrentLineText);
    public bool ShowsStatusPanel => IsLoading || HasStatus;

    /// <summary>The highlighted line moved (UI thread); views scroll it into view.</summary>
    public event EventHandler<int>? ActiveLineChanged;

    public LyricsViewModel(IAudioPlaybackEngine engine, ILyricsService lyricsService, UiActivityGate uiGate)
    {
        _engine = engine;
        _lyricsService = lyricsService;
        _uiGate = uiGate;
        _dispatcher = App.CurrentApp.UiDispatcher ?? DispatcherQueue.GetForCurrentThread();

        State = LyricsViewState.Idle;
        StatusText = Loc.Get("Lyrics_NoTrack");
        ActiveLineIndex = -1;

        _followTimer = _dispatcher.CreateTimer();
        _followTimer.Interval = FollowInterval;
        _followTimer.Tick += (_, _) => UpdateActiveLine();

        _engine.SnapshotChanged += OnSnapshotChanged;
        _uiGate.Resumed += (_, _) => _dispatcher.TryEnqueue(Refresh);
        // Keep the inner lambda: for a method group on a WinRT object, CsWinRT passes that object instead
        // of the delegate, and TryEnqueue throws InvalidCastException.
        _uiGate.Suspended += (_, _) => _dispatcher.TryEnqueue(() => _followTimer.Stop());
        ApplyPlayback(_engine.CurrentSnapshot);
    }

    /// <summary>A view that shows lyrics became visible.</summary>
    public void AttachView()
    {
        _attachedViews++;
        Refresh();
    }

    /// <summary>How much of an instrumental break has played (0–1).</summary>
    public double GetBreakProgress(LyricLineViewModel line)
        => line.BreakDuration > TimeSpan.Zero
            ? Math.Clamp((_engine.CurrentPosition - line.Timestamp) / line.BreakDuration, 0, 1)
            : 0;

    public void DetachView()
    {
        _attachedViews = Math.Max(0, _attachedViews - 1);
        UpdateFollowTimer();
    }

    [RelayCommand]
    private async Task SeekToLineAsync(LyricLineViewModel? line)
    {
        if (line is null)
        {
            return;
        }

        // A command's exception is rethrown on the UI thread and ends the app; PlayAsync throws when
        // re-opening a parked track fails (offline, …), which the player bar reports already.
        try
        {
            await _engine.SeekAsync(line.Timestamp);
            if (!_isPlaying)
            {
                await _engine.PlayAsync();
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("Lyrics", $"Seeking to a lyric line failed: {ex.Message}");
        }

        UpdateActiveLine();
    }

    [RelayCommand]
    private async Task RetryAsync()
    {
        if (_engine.CurrentSnapshot.CurrentTrack is { } track && _lyricsService is CompositeLyricsService composite)
        {
            composite.InvalidateNegativeCache(track.VideoId);
        }

        _loadedVideoId = null;
        await LoadCurrentAsync();
    }

    private void OnSnapshotChanged(object? sender, PlaybackSnapshot snapshot)
    {
        // Playback thread. Only wake the UI thread for a track or play-state change, and only when someone can see it.
        var videoId = snapshot.CurrentTrack?.VideoId;
        var playing = snapshot.Status is PlaybackStatus.Playing or PlaybackStatus.Buffering;
        if (string.Equals(videoId, _snapshotVideoId, StringComparison.Ordinal) && playing == _isPlaying &&
            !(_awaitingLength && LyricsLookupTiming.CanLookUp(snapshot)))
        {
            return;
        }

        _snapshotVideoId = videoId;
        _isPlaying = playing;
        if (_uiGate.IsUiActive && _attachedViews > 0)
        {
            _dispatcher.TryEnqueue(Refresh);
        }
    }

    private void ApplyPlayback(PlaybackSnapshot snapshot)
    {
        _snapshotVideoId = snapshot.CurrentTrack?.VideoId;
        _isPlaying = snapshot.Status is PlaybackStatus.Playing or PlaybackStatus.Buffering;
    }

    private void Refresh()
    {
        ApplyPlayback(_engine.CurrentSnapshot);
        if (_attachedViews > 0 && !string.Equals(_snapshotVideoId, _loadedVideoId, StringComparison.Ordinal))
        {
            _ = LoadCurrentAsync();
        }

        UpdateActiveLine();
        UpdateFollowTimer();
    }

    private async Task LoadCurrentAsync()
    {
        var generation = ++_loadGeneration;
        var snapshot = _engine.CurrentSnapshot;
        var track = snapshot.CurrentTrack;
        _loadedVideoId = track?.VideoId;
        _awaitingLength = false;
        ClearLines();

        if (track is null)
        {
            SetStatus(LyricsViewState.Idle, Loc.Get("Lyrics_NoTrack"));
            return;
        }

        State = LyricsViewState.Loading;
        StatusText = Loc.Get("Lyrics_Loading");

        if (!LyricsLookupTiming.CanLookUp(snapshot))
        {
            // A track without a known length (e.g. from a home card) is still opening: the lookup
            // waits for the player to report the length, since without it an LRCLIB search match
            // can't be accepted and a worse answer would be cached. OnSnapshotChanged loads again.
            _loadedVideoId = null;
            _awaitingLength = true;
            PerfLog.Write("Lyrics", $"{track.VideoId} view waits for the track to open");
            return;
        }

        // The queue's Track may not know its length yet; the player does.
        if (track.Duration <= TimeSpan.Zero && snapshot.Duration > TimeSpan.Zero)
        {
            track = track with { Duration = snapshot.Duration };
        }

        LyricsDocument? document;
        var perfStart = PerfLog.Start();
        PerfLog.Write("Lyrics", $"{track.VideoId} view requested");
        try
        {
            document = await _lyricsService.GetLyricsAsync(track);
        }
        catch (Exception ex)
        {
            DiagLog.Write("Lyrics", $"Lookup failed: {ex.Message}");
            if (generation == _loadGeneration)
            {
                SetStatus(LyricsViewState.Error, Loc.Get("Lyrics_Error"));
            }

            return;
        }

        if (generation != _loadGeneration)
        {
            return; // A newer track started meanwhile.
        }

        Apply(document);
        PerfLog.Write("Lyrics", $"{track.VideoId} view shown +{PerfLog.Ms(perfStart)}ms");
    }

    private void Apply(LyricsDocument? document)
    {
        AttributionText = string.IsNullOrWhiteSpace(document?.Attribution)
            ? null
            : Loc.Format("Lyrics_SourceFormat", document.Attribution);

        if (document is null)
        {
            SetStatus(LyricsViewState.NotFound, Loc.Get("Lyrics_NotFound"));
            return;
        }

        if (document.HasSyncedLyrics)
        {
            _syncedLines = LyricsTimeline.WithIntroBreak(document.SyncedLines);
            for (var i = 0; i < _syncedLines.Count; i++)
            {
                TimeSpan? end = i + 1 < _syncedLines.Count ? _syncedLines[i + 1].Timestamp : null;
                Lines.Add(new LyricLineViewModel(i, _syncedLines[i], end));
            }

            PlainText = null;
            State = LyricsViewState.Synced;
            UpdateActiveLine();
            UpdateFollowTimer();
            return;
        }

        if (document.IsInstrumental)
        {
            SetStatus(LyricsViewState.Instrumental, Loc.Get("Lyrics_Instrumental"));
            return;
        }

        if (document.HasPlainText)
        {
            PlainText = document.PlainText;
            State = LyricsViewState.Plain;
            return;
        }

        SetStatus(LyricsViewState.NotFound, Loc.Get("Lyrics_NotFound"));
    }

    private void SetStatus(LyricsViewState state, string text)
    {
        PlainText = null;
        StatusText = text;
        State = state;
        UpdateFollowTimer();
    }

    private void ClearLines()
    {
        _syncedLines = [];
        Lines.Clear();
        PlainText = null;
        AttributionText = null;
        CurrentLineText = null;
        ActiveLineIndex = -1;
    }

    private void UpdateFollowTimer()
    {
        var shouldRun = _attachedViews > 0 && _uiGate.IsUiActive && _isPlaying && State == LyricsViewState.Synced;
        if (shouldRun && !_followTimer.IsRunning)
        {
            _followTimer.Start();
        }
        else if (!shouldRun && _followTimer.IsRunning)
        {
            _followTimer.Stop();
        }

        IsFollowing = shouldRun;
    }

    private void UpdateActiveLine()
    {
        if (State != LyricsViewState.Synced || _syncedLines.Count == 0)
        {
            return;
        }

        var index = LyricsTimeline.FindActiveLineIndex(_syncedLines, _engine.CurrentPosition + LineLead);
        if (index == ActiveLineIndex)
        {
            return;
        }

        if (ActiveLineIndex >= 0 && ActiveLineIndex < Lines.Count)
        {
            Lines[ActiveLineIndex].IsActive = false;
        }

        ActiveLineIndex = index;
        if (index >= 0 && index < Lines.Count)
        {
            Lines[index].IsActive = true;
            CurrentLineText = Lines[index].Text;
        }
        else
        {
            CurrentLineText = null;
        }

        ActiveLineChanged?.Invoke(this, index);
    }
}
