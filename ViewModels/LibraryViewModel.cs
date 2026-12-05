using System.Collections.ObjectModel;
using System.ComponentModel;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.ViewModels;

public sealed partial class LibraryViewModel : ObservableObject
{
    private readonly IInnerTubeClient _innerTube;
    private readonly PlayerBarViewModel _playerBar;
    private readonly ShellViewModel _shell;

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _moreCts;
    private string? _likedContinuation;
    private int _likedGeneration;

    // Sort options per library page (keyed by browse id), as the server lists them, and the
    // reload continuation of the order picked (null: the server's default order).
    private readonly Dictionary<string, IReadOnlyList<ReloadOption>> _sortOptions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _sortTokens = new(StringComparer.Ordinal);
    private bool _syncingSort;

    private readonly Dictionary<string, string?> _tabContinuations = new(StringComparer.Ordinal);
    private int _tabGeneration;

    public ObservableCollection<TrackItemViewModel> LikedTracks { get; } = [];
    public ObservableCollection<TrackItemViewModel> Songs { get; } = [];
    public ObservableCollection<BrowseCardViewModel> Playlists { get; } = [];
    public ObservableCollection<BrowseCardViewModel> Albums { get; } = [];
    public ObservableCollection<BrowseCardViewModel> Artists { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLikedTab))]
    [NotifyPropertyChangedFor(nameof(IsPlaylistsTab))]
    [NotifyPropertyChangedFor(nameof(IsAlbumsTab))]
    [NotifyPropertyChangedFor(nameof(IsArtistsTab))]
    [NotifyPropertyChangedFor(nameof(IsSongsTab))]
    [NotifyPropertyChangedFor(nameof(IsTrackTab))]
    [NotifyPropertyChangedFor(nameof(VisibleTracks))]
    [NotifyPropertyChangedFor(nameof(CanSort))]
    [NotifyPropertyChangedFor(nameof(ShowListSkeleton))]
    [NotifyPropertyChangedFor(nameof(ShowGridSkeleton))]
    public partial string SelectedTab { get; set; }

    public ObservableCollection<string> SortLabels { get; } = [];

    [ObservableProperty]
    public partial int SelectedSortIndex { get; set; }

    // Artists tab: artists of saved tracks (default) or subscribed artists.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTrackArtistsSource))]
    public partial bool ShowSubscriptions { get; set; }

    public bool IsTrackArtistsSource => !ShowSubscriptions;

    [ObservableProperty]
    public partial bool HasMoreInTab { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMoreInTab { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    // True while loading with nothing on screen yet (first load); drives the skeleton placeholder.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowListSkeleton))]
    [NotifyPropertyChangedFor(nameof(ShowGridSkeleton))]
    public partial bool IsInitialLoading { get; set; }

    /// <summary>The selected tab loaded and has no items. False while loading and after an error.</summary>
    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMoreLiked { get; set; }

    [ObservableProperty]
    public partial bool HasMoreLiked { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    public bool IsLikedTab => string.Equals(SelectedTab, "liked", StringComparison.Ordinal);
    public bool IsPlaylistsTab => string.Equals(SelectedTab, "playlists", StringComparison.Ordinal);
    public bool IsAlbumsTab => string.Equals(SelectedTab, "albums", StringComparison.Ordinal);
    public bool IsArtistsTab => string.Equals(SelectedTab, "artists", StringComparison.Ordinal);
    public bool IsSongsTab => string.Equals(SelectedTab, "songs", StringComparison.Ordinal);
    public bool IsTrackTab => IsLikedTab || IsSongsTab;
    public bool CanSort => !IsLikedTab && SortLabels.Count > 0;

    /// <summary>Rows for the track-list tabs (liked songs or library songs).</summary>
    public ObservableCollection<TrackItemViewModel> VisibleTracks => IsSongsTab ? Songs : LikedTracks;

    // First-load skeletons: a track list for the track tabs, a card grid for the other tabs.
    public bool ShowListSkeleton => IsInitialLoading && IsTrackTab;
    public bool ShowGridSkeleton => IsInitialLoading && !IsTrackTab;

    public LibraryViewModel(
        IInnerTubeClient innerTube,
        PlayerBarViewModel playerBar,
        ShellViewModel shell)
    {
        _innerTube = innerTube;
        _playerBar = playerBar;
        _shell = shell;

        SelectedTab = "liked";
        StatusText = Loc.Get("Library_Loading");
        _playerBar.PropertyChanged += OnPlayerBarPropertyChanged;
    }

    public void Detach()
    {
        _playerBar.PropertyChanged -= OnPlayerBarPropertyChanged;
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();
        Interlocked.Exchange(ref _moreCts, null).CancelQuietly();
    }

    public async Task SelectTabAsync(string tab)
    {
        SelectedTab = tab;
        SyncSortLabels();
        await LoadActiveTabAsync();
    }

    /// <summary>Shows the current page's sort options (they differ per page) and its selection.</summary>
    private void SyncSortLabels()
    {
        _syncingSort = true;
        try
        {
            SortLabels.Clear();
            SelectedSortIndex = -1;
            var key = BrowseIdForTab(SelectedTab);
            if (!IsLikedTab && _sortOptions.TryGetValue(key, out var options))
            {
                foreach (var option in options)
                {
                    SortLabels.Add(option.Label);
                }

                var token = _sortTokens.GetValueOrDefault(key);
                var index = token is null
                    ? options.ToList().FindIndex(static o => o.IsSelected)
                    : options.ToList().FindIndex(o => o.ReloadContinuation == token);
                SelectedSortIndex = Math.Max(0, index);
            }
        }
        finally
        {
            _syncingSort = false;
        }

        OnPropertyChanged(nameof(CanSort));
    }

    partial void OnSelectedSortIndexChanged(int value)
    {
        if (_syncingSort || IsLikedTab)
        {
            return;
        }

        var key = BrowseIdForTab(SelectedTab);
        if (!_sortOptions.TryGetValue(key, out var options) || value < 0 || value >= options.Count)
        {
            return;
        }

        _sortTokens[key] = options[value].ReloadContinuation;
        ClearTab(SelectedTab);
        _ = LoadActiveTabAsync();
    }

    partial void OnShowSubscriptionsChanged(bool value)
    {
        Artists.Clear();
        SyncSortLabels();
        _ = LoadActiveTabAsync();
    }

    [RelayCommand]
    private void OpenHistory() => _shell.OpenHistoryCommand.Execute(null);

    [RelayCommand]
    private void ShowArtistsSource(string? source) => ShowSubscriptions = source == "subscriptions";

    private string BrowseIdForTab(string tab) => tab switch
    {
        "songs" => "FEmusic_liked_videos",
        "playlists" => "FEmusic_liked_playlists",
        "albums" => "FEmusic_liked_albums",
        _ => ShowSubscriptions ? "FEmusic_library_corpus_artists" : "FEmusic_library_corpus_track_artists"
    };

    /// <summary>Loads the first page of a sortable tab into its collection.</summary>
    private async Task LoadLibraryTabAsync(string tab, bool forceRefresh, CancellationToken token)
    {
        var key = BrowseIdForTab(tab);
        var sortToken = _sortTokens.GetValueOrDefault(key);
        var page = sortToken is null
            ? await _innerTube.GetLibraryFeedAsync(key, bypassCache: forceRefresh, cancellationToken: token)
            : await _innerTube.GetLibraryReloadAsync(sortToken, token);
        if (token.IsCancellationRequested)
        {
            return;
        }

        if (page.SortOptions.Count > 0)
        {
            _sortOptions[key] = page.SortOptions;
            if (tab == SelectedTab)
            {
                SyncSortLabels();
            }
        }

        _tabGeneration++;
        ClearTab(tab);
        AppendToTab(tab, page);
        _tabContinuations[tab] = page.ContinuationToken;
        HasMoreInTab = !string.IsNullOrWhiteSpace(page.ContinuationToken);
    }

    private void ClearTab(string tab)
    {
        switch (tab)
        {
            case "songs": Songs.Clear(); break;
            case "playlists": Playlists.Clear(); break;
            case "albums": Albums.Clear(); break;
            case "artists": Artists.Clear(); break;
        }
    }

    private int AppendToTab(string tab, BrowseFeedPage page)
    {
        var items = page.Sections.SelectMany(static s => s.Items).ToList();
        var playingId = _playerBar.CurrentTrackVideoId;
        var before = CountForTab(tab);
        foreach (var item in items)
        {
            switch (tab)
            {
                case "songs" when item.Track is { } track:
                    Songs.Add(new TrackItemViewModel(track, isPlaying: track.VideoId == playingId, indexNumber: Songs.Count + 1));
                    break;
                case "playlists" when item.Kind == BrowseItemKind.Playlist && !IsSystemPlaylist(item):
                    Playlists.Add(new BrowseCardViewModel(item));
                    break;
                case "albums" when item.Kind == BrowseItemKind.Album:
                    Albums.Add(new BrowseCardViewModel(item));
                    break;
                case "artists" when item.Kind == BrowseItemKind.Artist:
                    Artists.Add(new BrowseCardViewModel(item));
                    break;
            }
        }

        return CountForTab(tab) - before;
    }

    // "Liked music" and "Episodes for later" have their own entries; keep them out of the grid.
    private static bool IsSystemPlaylist(BrowseItem item)
        => item.BrowseId is "VLLM" or "VLSE" || item.PlaylistId is "LM" or "SE";

    private int CountForTab(string tab) => tab switch
    {
        "songs" => Songs.Count,
        "playlists" => Playlists.Count,
        "albums" => Albums.Count,
        "artists" => Artists.Count,
        _ => 0
    };

    [RelayCommand]
    private async Task LoadMoreInTabAsync()
    {
        var tab = SelectedTab;
        if (IsLoadingMoreInTab || IsLoading || IsLikedTab ||
            !_tabContinuations.TryGetValue(tab, out var requested) || string.IsNullOrWhiteSpace(requested))
        {
            return;
        }

        IsLoadingMoreInTab = true;
        var generation = _tabGeneration;
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _moreCts, cts).CancelQuietly();
        try
        {
            var page = await _innerTube.GetLibraryFeedAsync(BrowseIdForTab(tab), continuation: requested, cancellationToken: cts.Token);
            if (generation != _tabGeneration || cts.IsCancellationRequested || tab != SelectedTab)
            {
                return;
            }

            var added = AppendToTab(tab, page);
            var next = added == 0 || page.ContinuationToken == requested ? null : page.ContinuationToken;
            _tabContinuations[tab] = next;
            HasMoreInTab = !string.IsNullOrWhiteSpace(next);
            UpdateStatusText();
            if (!IsLoading)
            {
                UpdateIsEmpty();
            }
        }
        catch (OperationCanceledException)
        {
            // Page left or tab reloaded.
        }
        catch
        {
            if (generation == _tabGeneration)
            {
                HasMoreInTab = false;
            }
        }
        finally
        {
            IsLoadingMoreInTab = false;
            Interlocked.CompareExchange(ref _moreCts, null, cts);
            cts.Dispose();
        }
    }

    private void UpdateStatusText()
    {
        StatusText = SelectedTab switch
        {
            "songs" => Loc.FormatCount("Library_SongsStatus", Songs.Count, HasMoreInTab),
            "playlists" => Loc.FormatCount("Library_PlaylistsStatus", Playlists.Count, HasMoreInTab),
            "albums" => Loc.FormatCount("Library_AlbumsStatus", Albums.Count, HasMoreInTab),
            "artists" => Loc.FormatCount(
                ShowSubscriptions ? "Library_SubscriptionsStatus" : "Library_ArtistsStatus", Artists.Count, HasMoreInTab),
            _ => StatusText
        };
    }

    /// <summary>Only for after a successful load. A page can be empty but have a next one, when its items are filtered out.</summary>
    private void UpdateIsEmpty()
        => IsEmpty = IsLikedTab
            ? LikedTracks.Count == 0 && !HasMoreLiked
            : CountForTab(SelectedTab) == 0 && !HasMoreInTab;

    /// <summary>Pull-to-refresh: reload the active tab, bypassing the feed cache.</summary>
    public Task RefreshAsync() => LoadActiveTabAsync(forceRefresh: true);

    public async Task LoadActiveTabAsync(bool forceRefresh = false)
    {
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        IsLoading = true;
        IsEmpty = false;
        IsInitialLoading = SelectedTab switch
        {
            "liked" => LikedTracks.Count == 0,
            "songs" => Songs.Count == 0,
            "playlists" => Playlists.Count == 0,
            "albums" => Albums.Count == 0,
            "artists" => Artists.Count == 0,
            _ => false
        };
        try
        {
            switch (SelectedTab)
            {
                case "liked":
                    if (LikedTracks.Count == 0 || forceRefresh)
                    {
                        var detail = await _innerTube.GetCollectionDetailAsync("VLLM", bypassCache: forceRefresh, cancellationToken: cts.Token);
                        if (cts.IsCancellationRequested) return;

                        var playingId = _playerBar.CurrentTrackVideoId;
                        _likedGeneration++;
                        LikedTracks.Clear();
                        var idx = 1;
                        foreach (var track in detail.Tracks)
                        {
                            LikedTracks.Add(new TrackItemViewModel(
                                track with { IsLiked = true },
                                isPlaying: string.Equals(track.VideoId, playingId, StringComparison.Ordinal),
                                indexNumber: idx++));
                        }

                        _likedContinuation = detail.ContinuationToken;
                        HasMoreLiked = !string.IsNullOrWhiteSpace(_likedContinuation);
                    }

                    StatusText = Loc.FormatCount("Library_LikedStatus", LikedTracks.Count, HasMoreLiked);
                    break;

                default:
                    var tab = SelectedTab;
                    if (CountForTab(tab) == 0 || forceRefresh)
                    {
                        await LoadLibraryTabAsync(tab, forceRefresh, cts.Token);
                    }
                    else
                    {
                        HasMoreInTab = _tabContinuations.TryGetValue(tab, out var c) && !string.IsNullOrWhiteSpace(c);
                    }

                    UpdateStatusText();
                    break;
            }

            // A superseded load can end up here too.
            if (ReferenceEquals(_loadCts, cts))
            {
                UpdateIsEmpty();
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded load.
        }
        catch (Exception ex)
        {
            StatusText = Loc.Get("Library_LoadFailed");
            _shell.ShowBanner(InfoBarSeverity.Error, Loc.Get("Library_LoadFailedTitle"), ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoading = false;
                IsInitialLoading = false;
            }

            Interlocked.CompareExchange(ref _loadCts, null, cts);
            cts.Dispose();
        }
    }

    [RelayCommand]
    private async Task LoadMoreLikedAsync()
    {
        if (IsLoadingMoreLiked || string.IsNullOrWhiteSpace(_likedContinuation))
        {
            return;
        }

        IsLoadingMoreLiked = true;
        var generation = _likedGeneration;
        var requestedToken = _likedContinuation;
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _moreCts, cts).CancelQuietly();
        try
        {
            var next = await _innerTube.GetCollectionDetailAsync("VLLM", continuation: requestedToken, cancellationToken: cts.Token);
            if (generation != _likedGeneration || cts.IsCancellationRequested)
            {
                // The liked list was reloaded (e.g. pull-to-refresh) while this page was loading.
                return;
            }

            var playingId = _playerBar.CurrentTrackVideoId;
            var idx = LikedTracks.Count + 1;
            foreach (var track in next.Tracks)
            {
                LikedTracks.Add(new TrackItemViewModel(
                    track with { IsLiked = true },
                    isPlaying: string.Equals(track.VideoId, playingId, StringComparison.Ordinal),
                    indexNumber: idx++));
            }

            // Stop paging when the server returns nothing new or hands back the same token.
            _likedContinuation = next.Tracks.Count == 0 || next.ContinuationToken == requestedToken
                ? null
                : next.ContinuationToken;
            HasMoreLiked = !string.IsNullOrWhiteSpace(_likedContinuation);
            StatusText = Loc.FormatCount("Library_LikedStatus", LikedTracks.Count, HasMoreLiked);
            if (IsLikedTab && !IsLoading)
            {
                UpdateIsEmpty();
            }
        }
        catch (OperationCanceledException)
        {
            // Page left or list reloaded.
        }
        catch
        {
            if (generation == _likedGeneration)
            {
                HasMoreLiked = false;
            }
        }
        finally
        {
            IsLoadingMoreLiked = false;
            Interlocked.CompareExchange(ref _moreCts, null, cts);
            cts.Dispose();
        }
    }

    [RelayCommand]
    private async Task PlayAllLikedAsync()
    {
        if (LikedTracks.Count == 0)
        {
            return;
        }

        await _shell.PlayTracksQueueWithFeedbackAsync(LikedTracks.Select(static t => t.Track).ToList(), null, Loc.Get("Common_LikedMusic"), "LM");
    }

    public async Task PlayLikedTrackAsync(TrackItemViewModel item)
    {
        var idx = LikedTracks.IndexOf(item);
        if (idx >= 0)
        {
            await _shell.PlayTracksQueueWithFeedbackAsync(LikedTracks.Select(static t => t.Track).ToList(), idx, Loc.Get("Common_LikedMusic"), "LM");
        }
    }

    public async Task PlaySongAsync(TrackItemViewModel item)
    {
        var idx = Songs.IndexOf(item);
        if (idx >= 0)
        {
            await _shell.PlayTracksQueueWithFeedbackAsync(Songs.Select(static t => t.Track).ToList(), idx, Loc.Get("Library_SongsSource"));
        }
    }

    public void OpenCard(BrowseCardViewModel card)
    {
        _shell.OpenBrowseItem(card.Item);
    }

    private void OnPlayerBarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.Equals(e.PropertyName, nameof(PlayerBarViewModel.CurrentTrackVideoId), StringComparison.Ordinal))
        {
            return;
        }

        var playingId = _playerBar.CurrentTrackVideoId;
        foreach (var item in LikedTracks.Concat(Songs))
        {
            item.IsPlaying = string.Equals(item.VideoId, playingId, StringComparison.Ordinal);
        }
    }
}
