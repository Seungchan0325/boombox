using System.Collections.ObjectModel;
using System.ComponentModel;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Playback;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Boombox.ViewModels;

public sealed partial class SearchViewModel : ObservableObject
{
    private const string AlbumsSearchParams = "EgWKAQIYAWoMEAMQBBAJEAoQBRAV";
    private const string ArtistsSearchParams = "EgWKAQIgAWoMEAMQBBAJEAoQBRAV";
    private const string PlaylistsSearchParams = "EgeKAQQoAEABagwQAxAEEAkQChAFEBU=";

    private readonly IInnerTubeClient _innerTube;
    private readonly IAudioPlaybackEngine _playbackEngine;
    private readonly IQueueService _queueService;
    private readonly PlayerBarViewModel _playerBar;
    private readonly ShellViewModel _shell;

    private CancellationTokenSource? _searchCts;
    private Track? _topResultTrack;

    public ObservableCollection<TrackItemViewModel> FeaturedSongs { get; } = [];
    public ObservableCollection<TrackItemViewModel> MoreSongs { get; } = [];
    public ObservableCollection<BrowseCardViewModel> BrowseItems { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSongsFilter))]
    [NotifyPropertyChangedFor(nameof(IsAlbumsFilter))]
    [NotifyPropertyChangedFor(nameof(IsArtistsFilter))]
    [NotifyPropertyChangedFor(nameof(IsPlaylistsFilter))]
    public partial string SelectedFilter { get; set; }

    [ObservableProperty]
    public partial string Query { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    // True while a search runs with nothing on screen yet; drives the loading skeleton.
    [ObservableProperty]
    public partial bool IsInitialLoading { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial string StatusCaption { get; set; }

    [ObservableProperty]
    public partial bool HasResults { get; set; }

    [ObservableProperty]
    public partial bool HasMoreSongs { get; set; }

    [ObservableProperty]
    public partial bool HasBrowseItems { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial string TopResultTitle { get; set; }

    [ObservableProperty]
    public partial string TopResultArtist { get; set; }

    [ObservableProperty]
    public partial string TopResultMeta { get; set; }

    [ObservableProperty]
    public partial string? TopResultArtworkUrl { get; set; }

    public bool IsSongsFilter => string.Equals(SelectedFilter, "songs", StringComparison.Ordinal);
    public bool IsAlbumsFilter => string.Equals(SelectedFilter, "albums", StringComparison.Ordinal);
    public bool IsArtistsFilter => string.Equals(SelectedFilter, "artists", StringComparison.Ordinal);
    public bool IsPlaylistsFilter => string.Equals(SelectedFilter, "playlists", StringComparison.Ordinal);

    public SearchViewModel(
        IInnerTubeClient innerTube,
        IAudioPlaybackEngine playbackEngine,
        IQueueService queueService,
        PlayerBarViewModel playerBar,
        ShellViewModel shell)
    {
        _innerTube = innerTube;
        _playbackEngine = playbackEngine;
        _queueService = queueService;
        _playerBar = playerBar;
        _shell = shell;

        SelectedFilter = "songs";
        Query = string.Empty;
        StatusCaption = "상단 검색창에서 노래나 아티스트를 검색하세요.";
        TopResultTitle = string.Empty;
        TopResultArtist = string.Empty;
        TopResultMeta = string.Empty;

        _playerBar.PropertyChanged += OnPlayerBarPropertyChanged;
    }

    public void Detach()
    {
        _playerBar.PropertyChanged -= OnPlayerBarPropertyChanged;
        var prev = Interlocked.Exchange(ref _searchCts, null);
        prev.CancelQuietly();
    }

    public async Task SelectFilterAsync(string filter)
    {
        if (string.Equals(SelectedFilter, filter, StringComparison.Ordinal))
        {
            return;
        }

        SelectedFilter = filter;
        if (!string.IsNullOrWhiteSpace(Query))
        {
            await SearchAsync(Query, autoPlayFirst: false);
        }
    }

    public async Task<bool> SearchAsync(string query, bool autoPlayFirst = false)
    {
        var trimmed = query.Trim();
        Query = trimmed;
        if (string.IsNullOrEmpty(trimmed))
        {
            ClearResults();
            StatusCaption = "상단 검색창에서 노래나 아티스트를 검색하세요.";
            return false;
        }

        var prev = Interlocked.Exchange(ref _searchCts, null);
        prev.CancelQuietly();

        var cts = new CancellationTokenSource();
        _searchCts = cts;

        ErrorMessage = null;
        IsLoading = true;
        IsInitialLoading = !HasResults && !HasBrowseItems;
        IsEmpty = false;
        StatusCaption = $"'{trimmed}' 검색 중...";

        try
        {
            if (IsSongsFilter)
            {
                var tracks = await _innerTube.SearchSongsAsync(trimmed, cts.Token);
                if (cts.IsCancellationRequested) return false;

                PopulateSongResults(tracks);
                IsEmpty = tracks.Count == 0;
                StatusCaption = tracks.Count > 0
                    ? $"'{trimmed}' 노래 검색 결과 {tracks.Count}곡"
                    : $"'{trimmed}'에 대한 곡을 찾지 못했습니다.";

                if (autoPlayFirst && tracks.Count > 0)
                {
                    await PlayTrackAsync(tracks[0]);
                }

                return true;
            }
            else
            {
                var filterParams = SelectedFilter switch
                {
                    "albums" => AlbumsSearchParams,
                    "artists" => ArtistsSearchParams,
                    "playlists" => PlaylistsSearchParams,
                    _ => null
                };

                var page = await _innerTube.SearchAsync(trimmed, filterParams, cts.Token);
                if (cts.IsCancellationRequested) return false;

                var items = page.Sections.SelectMany(static s => s.Items).ToList();
                PopulateBrowseResults(items);
                IsEmpty = items.Count == 0;
                StatusCaption = items.Count > 0
                    ? $"'{trimmed}' 검색 결과 {items.Count}건"
                    : $"'{trimmed}'에 대한 결과를 찾지 못했습니다.";
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusCaption = "검색 중 오류가 발생했습니다.";
            return false;
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                IsLoading = false;
                IsInitialLoading = false;
            }

            Interlocked.CompareExchange(ref _searchCts, null, cts);
            cts.Dispose();
        }
    }

    [RelayCommand]
    private async Task PlayTopResultAsync()
    {
        if (_topResultTrack is not null)
        {
            await PlayTrackAsync(_topResultTrack);
        }
    }

    [RelayCommand]
    private void GoHome()
    {
        _shell.NavigateTo("home");
    }

    [RelayCommand]
    private async Task PlayTrackAsync(Track? track)
    {
        if (track is null)
        {
            return;
        }

        ErrorMessage = null;
        try
        {
            await _queueService.PlaySingleTrackAsync(track, startRadio: true);
            if (_playbackEngine is AudioPlaybackEngine engine && engine.CurrentResolvedStream is { } stream)
            {
                var bitrateKbps = stream.BitrateBps is { } bps ? $"{bps / 1000} kbps" : string.Empty;
                StatusCaption = $"재생 중: {track.Title} · itag {stream.Itag} ({bitrateKbps})";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    public void OpenCard(BrowseCardViewModel card)
    {
        _shell.OpenBrowseItem(card.Item);
    }

    private void PopulateSongResults(IReadOnlyList<Track> tracks)
    {
        FeaturedSongs.Clear();
        MoreSongs.Clear();
        BrowseItems.Clear();
        HasBrowseItems = false;

        _topResultTrack = tracks.Count > 0 ? tracks[0] : null;
        HasResults = _topResultTrack is not null;

        if (_topResultTrack is { } top)
        {
            TopResultTitle = top.Title;
            TopResultArtist = top.ArtistsDisplay;
            var albumPart = top.Album is { Title.Length: > 0 } album ? $"{album.Title} · " : string.Empty;
            TopResultMeta = $"{albumPart}{UiFormat.FormatTime(top.Duration)}";
            TopResultArtworkUrl = top.ThumbnailUrl;
        }

        var playingId = _playerBar.CurrentTrackVideoId;
        foreach (var track in tracks.Take(4))
        {
            FeaturedSongs.Add(new TrackItemViewModel(track, isPlaying: string.Equals(track.VideoId, playingId, StringComparison.Ordinal)));
        }

        foreach (var track in tracks.Skip(4))
        {
            MoreSongs.Add(new TrackItemViewModel(track, isPlaying: string.Equals(track.VideoId, playingId, StringComparison.Ordinal)));
        }

        HasMoreSongs = MoreSongs.Count > 0;
    }

    private void PopulateBrowseResults(IReadOnlyList<BrowseItem> items)
    {
        FeaturedSongs.Clear();
        MoreSongs.Clear();
        BrowseItems.Clear();
        _topResultTrack = null;
        HasResults = false;
        HasMoreSongs = false;

        foreach (var item in items)
        {
            BrowseItems.Add(new BrowseCardViewModel(item));
        }

        HasBrowseItems = BrowseItems.Count > 0;
    }

    private void ClearResults()
    {
        FeaturedSongs.Clear();
        MoreSongs.Clear();
        BrowseItems.Clear();
        _topResultTrack = null;
        HasResults = false;
        HasMoreSongs = false;
        HasBrowseItems = false;
        IsEmpty = false;
    }

    private void OnPlayerBarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.Equals(e.PropertyName, nameof(PlayerBarViewModel.CurrentTrackVideoId), StringComparison.Ordinal))
        {
            return;
        }

        var playingId = _playerBar.CurrentTrackVideoId;
        foreach (var item in FeaturedSongs)
        {
            item.IsPlaying = string.Equals(item.VideoId, playingId, StringComparison.Ordinal);
        }

        foreach (var item in MoreSongs)
        {
            item.IsPlaying = string.Equals(item.VideoId, playingId, StringComparison.Ordinal);
        }
    }
}
