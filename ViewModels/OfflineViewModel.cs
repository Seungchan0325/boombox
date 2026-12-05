using System.Collections.ObjectModel;
using System.ComponentModel;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.ViewModels;

public sealed partial class OfflineTrackItemViewModel : ObservableObject
{
    public OfflineTrackItemViewModel(OfflineTrack item)
    {
        Track = item.Track;
        Row = new TrackItemViewModel(item.Track);
        StatusText = string.Empty;
        Update(item);
    }

    public Track Track { get; }

    /// <summary>The song for the shared row.</summary>
    public TrackItemViewModel Row { get; }

    public string VideoId => Track.VideoId;
    public string Title => Track.Title;
    public string Subtitle => UiFormat.JoinTrackMeta(Track);
    public string RemoveLabel => Loc.Format("Offline_RemoveItemFormat", Title);

    [ObservableProperty]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    public partial bool IsSaved { get; set; }

    /// <summary>Saved on its own. Tracks that are only in a saved collection are removed with it.</summary>
    [ObservableProperty]
    public partial bool IsPinned { get; set; }

    public bool IsFailed { get; private set; }

    public void Update(OfflineTrack item)
    {
        IsSaved = item.State == OfflineTrackState.Completed;
        IsFailed = item.State == OfflineTrackState.Failed;
        IsPinned = item.IsPinned;
        StatusText = item.State switch
        {
            OfflineTrackState.Completed when item.IsMissingFromCollection => Loc.Get("Offline_StateMissing"),
            OfflineTrackState.Completed => UiFormat.FormatByteSize(item.SizeBytes),
            OfflineTrackState.Downloading => Loc.Get("Offline_StateDownloading"),
            OfflineTrackState.Failed => Loc.Get("Offline_StateFailed"),
            OfflineTrackState.Unavailable => Loc.Get("Offline_StateUnavailable"),
            _ => Loc.Get("Offline_StateQueued")
        };
    }

    public override string ToString() => $"{Title}, {Subtitle}";
}

public sealed partial class OfflineCollectionItemViewModel : ObservableObject
{
    public OfflineCollectionItemViewModel(OfflineCollection item, bool isSelected)
    {
        Title = item.Title;
        BrowseId = item.BrowseId;
        ThumbnailUrl = item.ThumbnailUrl;
        ProgressText = Loc.Format("Offline_CollectionProgressFormat", item.CompletedCount, item.TrackCount);
        IsSelected = isSelected;
    }

    public string BrowseId { get; }
    public string Title { get; }
    public string? ThumbnailUrl { get; }
    public string ProgressText { get; }
    public string RemoveLabel => Loc.Format("Offline_RemoveItemFormat", Title);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

public sealed partial class OfflineViewModel : ObservableObject
{
    // Downloads change the repository several times a second.
    private static readonly TimeSpan ReloadThrottle = TimeSpan.FromMilliseconds(500);

    private readonly OfflineRepository _repository;
    private readonly IOfflineSyncService _sync;
    private readonly ShellViewModel _shell;
    private readonly PlayerBarViewModel _playerBar;
    private string? _selectedBrowseId;
    private bool _isAttached;
    private bool _isReloadScheduled;
    private int _reloadVersion;

    public OfflineViewModel(
        OfflineRepository repository,
        IOfflineSyncService sync,
        ShellViewModel shell,
        PlayerBarViewModel playerBar)
    {
        _playerBar = playerBar;
        _repository = repository;
        _sync = sync;
        _shell = shell;
        SummaryText = string.Empty;
        TracksTitle = Loc.Get("Offline_AllTracks");
    }

    public ObservableCollection<OfflineCollectionItemViewModel> Collections { get; } = [];

    public ObservableCollection<OfflineTrackItemViewModel> Tracks { get; } = [];

    [ObservableProperty]
    public partial string SummaryText { get; set; }

    [ObservableProperty]
    public partial string TracksTitle { get; set; }

    [ObservableProperty]
    public partial bool HasContent { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool HasCollections { get; set; }

    [ObservableProperty]
    public partial bool HasFailedTracks { get; set; }

    [ObservableProperty]
    public partial bool HasSelection { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncCommand))]
    public partial bool IsSyncing { get; set; }

    private bool CanSync => !IsSyncing;

    public void Attach()
    {
        if (!_isAttached)
        {
            _isAttached = true;
            _repository.Changed += OnRepositoryChanged;
            _playerBar.PropertyChanged += OnPlayerBarPropertyChanged;
            _ = ReloadAsync();
        }
    }

    public void Detach()
    {
        _isAttached = false;
        _repository.Changed -= OnRepositoryChanged;
        _playerBar.PropertyChanged -= OnPlayerBarPropertyChanged;
    }

    private void OnPlayerBarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(PlayerBarViewModel.CurrentTrackVideoId), StringComparison.Ordinal))
        {
            SyncPlayingTrack();
        }
    }

    private void SyncPlayingTrack()
    {
        var playingId = _playerBar.CurrentTrackVideoId;
        foreach (var item in Tracks)
        {
            item.Row.IsPlaying = string.Equals(item.VideoId, playingId, StringComparison.Ordinal);
        }
    }

    /// <summary>Shows one collection's tracks; selecting it again shows every track.</summary>
    public void ToggleCollection(OfflineCollectionItemViewModel item)
    {
        _selectedBrowseId = item.IsSelected ? null : item.BrowseId;
        _ = ReloadAsync();
    }

    [RelayCommand]
    private void ShowAll()
    {
        _selectedBrowseId = null;
        _ = ReloadAsync();
    }

    public Task PlayTrackAsync(OfflineTrackItemViewModel item)
    {
        if (!item.IsSaved)
        {
            _shell.ShowBanner(InfoBarSeverity.Informational, Loc.Get("Offline_NotReadyTitle"), item.Title);
            return Task.CompletedTask;
        }

        return PlaySavedAsync(item.VideoId);
    }

    [RelayCommand]
    private Task PlayAllAsync() => PlaySavedAsync(startVideoId: null);

    /// <summary>Queues only finished downloads, so the queue also works without a network.</summary>
    private Task PlaySavedAsync(string? startVideoId)
    {
        var tracks = Tracks.Where(static t => t.IsSaved).Select(static t => t.Track).ToList();
        if (tracks.Count == 0)
        {
            return Task.CompletedTask;
        }

        int? start = startVideoId is null ? null : Math.Max(0, tracks.FindIndex(t => t.VideoId == startVideoId));
        return _shell.PlayTracksQueueWithFeedbackAsync(tracks, start, TracksTitle);
    }

    [RelayCommand(CanExecute = nameof(CanSync))]
    private async Task SyncAsync()
    {
        IsSyncing = true;
        try
        {
            var result = await _sync.SyncOfflinePlaylistsAsync();
            var hasProblem = result.Failed > 0 || result.SkippedOtherAccount > 0;
            _shell.ShowBanner(
                hasProblem ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                Loc.Get("Offline_SyncDoneTitle"),
                hasProblem
                    ? Loc.Format("Offline_SyncProblemFormat", result.Synced, result.Failed, result.SkippedOtherAccount)
                    : Loc.Format("Offline_SyncDoneFormat", result.Synced));
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Error, Loc.Get("Offline_ErrorTitle"), ex.Message);
        }
        finally
        {
            IsSyncing = false;
        }
    }

    [RelayCommand]
    private async Task RetryFailedAsync()
    {
        try
        {
            await _sync.RetryFailedAsync();
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Error, Loc.Get("Offline_ErrorTitle"), ex.Message);
        }
    }

    private void OnRepositoryChanged(object? sender, EventArgs e)
        => App.CurrentApp.UiDispatcher?.TryEnqueue(async () =>
        {
            if (_isReloadScheduled || !_isAttached)
            {
                return;
            }

            _isReloadScheduled = true;
            await Task.Delay(ReloadThrottle);
            _isReloadScheduled = false;
            if (_isAttached)
            {
                await ReloadAsync();
            }
        });

    private async Task ReloadAsync()
    {
        var version = ++_reloadVersion;
        try
        {
            var selected = _selectedBrowseId;
            var (collections, tracks, size, total, hasFailed) = await Task.Run(() =>
            {
                var all = _repository.GetTracks();
                return (
                    _repository.GetCollections(),
                    selected is null ? all : _repository.GetTracks(selected),
                    _repository.GetTotalSizeBytes(),
                    all.Count,
                    all.Any(static t => t.State == OfflineTrackState.Failed));
            });

            if (version != _reloadVersion)
            {
                return;
            }

            if (selected is not null && collections.All(c => c.BrowseId != selected))
            {
                // The selected collection was removed.
                _selectedBrowseId = null;
                await ReloadAsync();
                return;
            }

            Collections.Clear();
            foreach (var collection in collections)
            {
                Collections.Add(new OfflineCollectionItemViewModel(collection, collection.BrowseId == selected));
            }

            SyncTracks(tracks);
            SyncPlayingTrack();
            SummaryText = Loc.Format("Offline_SummaryFormat", total, UiFormat.FormatByteSize(size));
            TracksTitle = collections.FirstOrDefault(c => c.BrowseId == selected)?.Title ?? Loc.Get("Offline_AllTracks");
            HasSelection = selected is not null;
            HasCollections = collections.Count > 0;
            HasFailedTracks = hasFailed;
            HasContent = total > 0 || HasCollections;
            IsEmpty = !HasContent;
        }
        catch (Exception ex)
        {
            DiagLog.Write("Offline", $"Could not load the offline page: {ex}");
            _shell.ShowBanner(InfoBarSeverity.Error, Loc.Get("Offline_ErrorTitle"), ex.Message);
        }
    }

    /// <summary>Updates rows in place while the list is the same, so progress doesn't reset scrolling or focus.</summary>
    private void SyncTracks(IReadOnlyList<OfflineTrack> tracks)
    {
        if (Tracks.Select(static t => t.VideoId).SequenceEqual(tracks.Select(static t => t.Track.VideoId)))
        {
            for (var i = 0; i < tracks.Count; i++)
            {
                Tracks[i].Update(tracks[i]);
            }

            return;
        }

        Tracks.Clear();
        foreach (var track in tracks)
        {
            Tracks.Add(new OfflineTrackItemViewModel(track));
        }
    }
}
