using System.Collections.ObjectModel;
using System.ComponentModel;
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

    public ObservableCollection<TrackItemViewModel> LikedTracks { get; } = [];
    public ObservableCollection<PlaylistSummary> Playlists { get; } = [];
    public ObservableCollection<BrowseCardViewModel> Albums { get; } = [];
    public ObservableCollection<BrowseCardViewModel> Artists { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLikedTab))]
    [NotifyPropertyChangedFor(nameof(IsPlaylistsTab))]
    [NotifyPropertyChangedFor(nameof(IsAlbumsTab))]
    [NotifyPropertyChangedFor(nameof(IsArtistsTab))]
    [NotifyPropertyChangedFor(nameof(ShowListSkeleton))]
    [NotifyPropertyChangedFor(nameof(ShowGridSkeleton))]
    public partial string SelectedTab { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    // True while loading with nothing on screen yet (first load); drives the skeleton placeholder.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowListSkeleton))]
    [NotifyPropertyChangedFor(nameof(ShowGridSkeleton))]
    public partial bool IsInitialLoading { get; set; }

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

    // First-load skeletons: a track list for the liked tab, a card grid for the other tabs.
    public bool ShowListSkeleton => IsInitialLoading && IsLikedTab;
    public bool ShowGridSkeleton => IsInitialLoading && !IsLikedTab;

    public LibraryViewModel(
        IInnerTubeClient innerTube,
        PlayerBarViewModel playerBar,
        ShellViewModel shell)
    {
        _innerTube = innerTube;
        _playerBar = playerBar;
        _shell = shell;

        SelectedTab = "liked";
        StatusText = "보관함을 불러오는 중...";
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
        await LoadActiveTabAsync();
    }

    /// <summary>Pull-to-refresh: reload the active tab, bypassing the feed cache.</summary>
    public Task RefreshAsync() => LoadActiveTabAsync(forceRefresh: true);

    public async Task LoadActiveTabAsync(bool forceRefresh = false)
    {
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        IsLoading = true;
        IsInitialLoading = SelectedTab switch
        {
            "liked" => LikedTracks.Count == 0,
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

                    StatusText = $"좋아요 표시한 음악 {LikedTracks.Count}곡" + (HasMoreLiked ? "+" : string.Empty);
                    break;

                case "playlists":
                    if (Playlists.Count == 0 || forceRefresh)
                    {
                        var playlists = await _innerTube.GetLibraryPlaylistsAsync(bypassCache: forceRefresh, cancellationToken: cts.Token);
                        if (cts.IsCancellationRequested) return;

                        Playlists.Clear();
                        foreach (var pl in playlists)
                        {
                            Playlists.Add(pl);
                        }
                    }

                    StatusText = $"내 재생목록 {Playlists.Count}개";
                    break;

                case "albums":
                    if (Albums.Count == 0 || forceRefresh)
                    {
                        var albums = await _innerTube.GetLibraryAlbumsAsync(bypassCache: forceRefresh, cancellationToken: cts.Token);
                        if (cts.IsCancellationRequested) return;

                        Albums.Clear();
                        foreach (var alb in albums)
                        {
                            Albums.Add(new BrowseCardViewModel(alb));
                        }
                    }

                    StatusText = $"저장한 앨범 {Albums.Count}개";
                    break;

                case "artists":
                    if (Artists.Count == 0 || forceRefresh)
                    {
                        var artists = await _innerTube.GetLibraryArtistsAsync(bypassCache: forceRefresh, cancellationToken: cts.Token);
                        if (cts.IsCancellationRequested) return;

                        Artists.Clear();
                        foreach (var art in artists)
                        {
                            Artists.Add(new BrowseCardViewModel(art));
                        }
                    }

                    StatusText = $"보관함 아티스트 {Artists.Count}명";
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded load.
        }
        catch (Exception ex)
        {
            StatusText = "보관함을 불러오지 못했습니다.";
            _shell.ShowBanner(InfoBarSeverity.Error, "보관함 로드 실패", ex.Message);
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
            StatusText = $"좋아요 표시한 음악 {LikedTracks.Count}곡" + (HasMoreLiked ? "+" : string.Empty);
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

        await _shell.PlayTracksQueueWithFeedbackAsync(LikedTracks.Select(static t => t.Track).ToList(), 0);
    }

    public async Task PlayLikedTrackAsync(TrackItemViewModel item)
    {
        var idx = LikedTracks.IndexOf(item);
        if (idx >= 0)
        {
            await _shell.PlayTracksQueueWithFeedbackAsync(LikedTracks.Select(static t => t.Track).ToList(), idx);
        }
    }

    public void OpenPlaylist(PlaylistSummary playlist)
    {
        _shell.OpenCollection($"VL{playlist.PlaylistId}", playlist.Title);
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
        foreach (var item in LikedTracks)
        {
            item.IsPlaying = string.Equals(item.VideoId, playingId, StringComparison.Ordinal);
        }
    }
}
