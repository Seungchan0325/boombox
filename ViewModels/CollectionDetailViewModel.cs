using System.Collections.ObjectModel;
using System.ComponentModel;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.ViewModels;

public sealed partial class CollectionDetailViewModel : ObservableObject
{
    private readonly IInnerTubeClient _innerTube;
    private readonly IInnerTubeWriteClient _writeClient;
    private readonly IQueueService _queueService;
    private readonly PlayerBarViewModel _playerBar;
    private readonly ShellViewModel _shell;

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _moreCts;
    private CollectionDetail? _detail;
    private string? _continuationToken;
    private int _trackListGeneration;

    public ObservableCollection<TrackItemViewModel> Tracks { get; } = [];

    // Sorting: your playlist replays the server's sort menu; other collections sort the loaded rows.
    private static readonly string[] ClientSortLabels = ["기본 순서", "제목", "아티스트", "앨범"];
    private IReadOnlyList<PlaylistSortOption> _serverSortOptions = [];
    private bool _serverSort;
    private bool _syncingSort;
    private List<TrackItemViewModel>? _unsortedOrder;
    private bool _chipActive;

    // Your playlist's 추천 shelf: tracks you can add with "+", refreshed with 새로고침.
    private string? _suggestionsReload;

    public ObservableCollection<TrackItemViewModel> Suggestions { get; } = [];

    [ObservableProperty]
    public partial bool HasSuggestions { get; set; }

    [ObservableProperty]
    public partial string SuggestionsTitle { get; set; } = "추천";

    /// <summary>Mood / genre chips that reload the track list (liked songs).</summary>
    public ObservableCollection<MoodChipViewModel> FilterChips { get; } = [];

    [ObservableProperty]
    public partial bool HasFilterChips { get; set; }

    public ObservableCollection<string> SortLabels { get; } = [];

    [ObservableProperty]
    public partial bool HasSortOptions { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReorder))]
    public partial int SelectedSortIndex { get; set; }

    /// <summary>Shelves under an album (other versions, more from the artist).</summary>
    public ObservableCollection<BrowseSectionViewModel> RelatedSections { get; } = [];

    /// <summary>Albums show track numbers. Set before the rows are created.</summary>
    public bool IsAlbum => _detail?.IsAlbum ?? false;

    [ObservableProperty]
    public partial bool IsExplicit { get; set; }

    [ObservableProperty]
    public partial bool HasRelatedSections { get; set; }

    [ObservableProperty]
    public partial string BrowseId { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial string TypeBadge { get; set; }

    [ObservableProperty]
    public partial string Subtitle { get; set; }

    [ObservableProperty]
    public partial string Description { get; set; }

    [ObservableProperty]
    public partial string? ThumbnailUrl { get; set; }

    [ObservableProperty]
    public partial string? AuthorName { get; set; }

    [ObservableProperty]
    public partial string? AuthorBrowseId { get; set; }

    [ObservableProperty]
    public partial string SummaryStats { get; set; }

    [ObservableProperty]
    public partial bool IsOwnedPlaylist { get; set; }

    // Save-to-library toggle (albums and other people's playlists).
    [ObservableProperty]
    public partial bool CanSaveToLibrary { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveToLibraryLabel))]
    [NotifyPropertyChangedFor(nameof(SaveToLibraryGlyph))]
    public partial bool IsSavedToLibrary { get; set; }

    public string SaveToLibraryLabel => IsSavedToLibrary ? "보관함에서 삭제" : "보관함에 저장";

    public string SaveToLibraryGlyph => IsSavedToLibrary ? "\uE8D9" : "\uE8F4";

    [ObservableProperty]
    public partial bool CanSaveOffline { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OfflineLabel))]
    [NotifyPropertyChangedFor(nameof(OfflineGlyph))]
    public partial bool IsSavedOffline { get; set; }

    public string OfflineLabel => Loc.Get(IsSavedOffline ? "Offline_Remove" : "Offline_Save");

    public string OfflineGlyph => IsSavedOffline ? "\uE73E" : "\uE896";

    /// <summary>True while the track list is being read, so a second click doesn't start over.</summary>
    [ObservableProperty]
    public partial bool IsOfflineBusy { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    // True while loading with nothing on screen yet (first load); drives the skeleton placeholder.
    [ObservableProperty]
    public partial bool IsInitialLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    public partial bool HasAuthorLink { get; set; }

    [ObservableProperty]
    public partial bool HasTracks { get; set; }

    /// <summary>In-page search over the loaded tracks (title, artist, album).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayTracks))]
    [NotifyPropertyChangedFor(nameof(IsFiltering))]
    [NotifyPropertyChangedFor(nameof(CanReorder))]
    public partial string FilterText { get; set; } = string.Empty;

    public bool IsFiltering => !string.IsNullOrWhiteSpace(FilterText);

    /// <summary>Drag-to-reorder: your own playlist, unfiltered (positions must be the real ones).</summary>
    public bool CanReorder => IsOwnedPlaylist && !IsFiltering && !_chipActive && (_serverSort || SelectedSortIndex <= 0);

    /// <summary>The rows on screen: every loaded track, or the ones matching <see cref="FilterText"/>.</summary>
    public IReadOnlyList<TrackItemViewModel> DisplayTracks => IsFiltering
        ? Tracks.Where(t => MatchesFilter(t, FilterText.Trim())).ToList()
        : Tracks;

    /// <summary>Current privacy of your playlist (PRIVATE / UNLISTED / PUBLIC), for the edit dialog.</summary>
    public string? PrivacyStatus => _detail?.PrivacyStatus;

    private static bool MatchesFilter(TrackItemViewModel t, string query)
        => t.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
           || t.Track.Artists.Any(a => a.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
           || (t.Track.Album?.Title?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false);

    public CollectionDetailViewModel(
        IInnerTubeClient innerTube,
        IInnerTubeWriteClient writeClient,
        IQueueService queueService,
        PlayerBarViewModel playerBar,
        ShellViewModel shell)
    {
        _innerTube = innerTube;
        _writeClient = writeClient;
        _queueService = queueService;
        _playerBar = playerBar;
        _shell = shell;

        BrowseId = string.Empty;
        Title = "불러오는 중...";
        TypeBadge = "컬렉션";
        Subtitle = string.Empty;
        Description = string.Empty;
        SummaryStats = string.Empty;

        _playerBar.PropertyChanged += OnPlayerBarPropertyChanged;
        Tracks.CollectionChanged += (_, _) =>
        {
            HasTracks = Tracks.Count > 0;
            if (IsFiltering)
            {
                OnPropertyChanged(nameof(DisplayTracks));
            }
        };
    }

    public void Detach()
    {
        _playerBar.PropertyChanged -= OnPlayerBarPropertyChanged;
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();
        Interlocked.Exchange(ref _moreCts, null).CancelQuietly();
    }

    /// <summary>Pull-to-refresh: reload this album / playlist, bypassing the feed cache.</summary>
    public Task RefreshAsync() =>
        string.IsNullOrWhiteSpace(BrowseId) ? Task.CompletedTask : LoadAsync(BrowseId, titleHint: null, bypassCache: true);

    public async Task LoadAsync(string browseId, string? titleHint = null, bool bypassCache = false)
    {
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        BrowseId = browseId;
        if (!string.IsNullOrWhiteSpace(titleHint))
        {
            Title = titleHint;
        }

        IsLoading = true;
        IsInitialLoading = Tracks.Count == 0;
        try
        {
            var detail = await _innerTube.GetCollectionDetailAsync(browseId, bypassCache: bypassCache, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            _trackListGeneration++;
            _detail = detail;
            _continuationToken = detail.ContinuationToken;
            HasMore = !string.IsNullOrWhiteSpace(_continuationToken);

            Title = detail.Title;
            TypeBadge = detail.IsAlbum ? "앨범" : (detail.IsLikedSongs ? "좋아요 표시한 음악" : (detail.IsOwned ? "내 재생목록" : "재생목록"));
            Subtitle = detail.Subtitle ?? string.Empty;
            Description = detail.Description ?? string.Empty;
            ThumbnailUrl = detail.ThumbnailUrl;
            AuthorName = detail.AuthorName;
            AuthorBrowseId = detail.AuthorBrowseId;
            HasAuthorLink = !string.IsNullOrWhiteSpace(detail.AuthorBrowseId) && !string.IsNullOrWhiteSpace(detail.AuthorName);
            IsOwnedPlaylist = detail.IsOwned && !string.IsNullOrWhiteSpace(detail.PlaylistId);
            OnPropertyChanged(nameof(CanReorder));
            OnPropertyChanged(nameof(PrivacyStatus));
            FilterText = string.Empty;
            CanSaveToLibrary = detail.LibraryToggle is not null && !IsOwnedPlaylist && !detail.IsLikedSongs;
            IsSavedToLibrary = detail.LibraryToggle?.IsSaved ?? false;

            CanSaveOffline = Boombox.Views.Helpers.OfflineActions.CanSaveCollection(BrowseId) && detail.Tracks.Count > 0;
            IsSavedOffline = CanSaveOffline && Boombox.Views.Helpers.OfflineActions.IsCollectionSaved(BrowseId);

            RebuildTrackRows(detail.Tracks);
            SyncListControls(detail);
            IsExplicit = detail.IsExplicit;
            RelatedSections.Clear();
            foreach (var section in detail.RelatedSections)
            {
                RelatedSections.Add(new BrowseSectionViewModel(section, maxItems: 24));
            }

            HasRelatedSections = RelatedSections.Count > 0;
            _ = LoadSuggestionsAsync(detail, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded load.
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Error, "상세 로드 실패", ex.Message);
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
    private async Task LoadMoreAsync()
    {
        if (IsLoadingMore || string.IsNullOrWhiteSpace(_continuationToken))
        {
            return;
        }

        IsLoadingMore = true;
        var generation = _trackListGeneration;
        var requestedToken = _continuationToken;
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _moreCts, cts).CancelQuietly();
        try
        {
            var page = await _innerTube.GetCollectionDetailAsync(BrowseId, continuation: requestedToken, cancellationToken: cts.Token);
            if (generation != _trackListGeneration || cts.IsCancellationRequested)
            {
                // The track list was reloaded (e.g. pull-to-refresh) while this page was loading.
                return;
            }

            var playingId = _playerBar.CurrentTrackVideoId;
            var idx = Tracks.Count + 1;
            var before = Tracks.Count;
            foreach (var track in page.Tracks)
            {
                Tracks.Add(new TrackItemViewModel(
                    track,
                    isPlaying: string.Equals(track.VideoId, playingId, StringComparison.Ordinal),
                    indexNumber: idx++,
                    canRemoveFromPlaylist: IsOwnedPlaylist));
            }

            // Keep a client-side sort applied to the rows that just arrived.
            if (_unsortedOrder is not null)
            {
                _unsortedOrder.AddRange(Tracks.Skip(before));
                ApplyClientSort(SelectedSortIndex);
            }

            // Stop paging when the server returns nothing new or hands back the same token.
            _continuationToken = page.Tracks.Count == 0 || page.ContinuationToken == requestedToken
                ? null
                : page.ContinuationToken;
            HasMore = !string.IsNullOrWhiteSpace(_continuationToken);
            UpdateSummaryStats();
        }
        catch (OperationCanceledException)
        {
            // Page left or list reloaded.
        }
        catch
        {
            if (generation == _trackListGeneration)
            {
                HasMore = false;
            }
        }
        finally
        {
            IsLoadingMore = false;
            Interlocked.CompareExchange(ref _moreCts, null, cts);
            cts.Dispose();
        }
    }

    [RelayCommand]
    private async Task ToggleSavedToLibraryAsync()
    {
        if (_detail?.LibraryToggle is not { } toggle)
        {
            return;
        }

        var save = !IsSavedToLibrary;
        IsSavedToLibrary = save;
        try
        {
            if (!await _writeClient.SetCollectionSavedAsync(toggle, save))
            {
                throw new InvalidOperationException("보관함 상태를 바꿀 수 없는 항목입니다.");
            }

            _detail = _detail with { LibraryToggle = toggle with { IsSaved = save } };
            _shell.ShowBanner(InfoBarSeverity.Success, save ? "보관함에 저장됨" : "보관함에서 삭제됨", $"'{Title}'");
        }
        catch (Exception ex)
        {
            IsSavedToLibrary = !save;
            _shell.ShowBanner(InfoBarSeverity.Error, "보관함 변경 실패", ex.Message);
        }
    }

    /// <summary>Chips and the sort box for a freshly loaded collection.</summary>
    private void SyncListControls(CollectionDetail detail)
    {
        _chipActive = false;
        FilterChips.Clear();
        foreach (var chip in detail.FilterChips)
        {
            FilterChips.Add(new MoodChipViewModel(chip.Label, chip.ReloadContinuation, chip.IsSelected, automationPrefix: "CollectionChip"));
        }

        HasFilterChips = FilterChips.Count > 0;

        _syncingSort = true;
        try
        {
            SortLabels.Clear();
            SelectedSortIndex = -1;
            _serverSortOptions = IsOwnedPlaylist ? detail.SortOptions : [];
            _serverSort = _serverSortOptions.Count > 0;
            if (_serverSort)
            {
                foreach (var option in _serverSortOptions)
                {
                    SortLabels.Add(option.Label);
                }

                SelectedSortIndex = Math.Max(0, _serverSortOptions.ToList().FindIndex(static o => o.IsSelected));
            }
            else if (!detail.IsAlbum)
            {
                foreach (var label in ClientSortLabels)
                {
                    SortLabels.Add(label);
                }

                SelectedSortIndex = 0;
            }
        }
        finally
        {
            _syncingSort = false;
        }

        HasSortOptions = SortLabels.Count > 0;
        OnPropertyChanged(nameof(CanReorder));
    }

    partial void OnSelectedSortIndexChanged(int value)
    {
        if (_syncingSort || value < 0)
        {
            return;
        }

        if (_serverSort)
        {
            if (value < _serverSortOptions.Count && !_serverSortOptions[value].IsSelected)
            {
                _ = ApplyServerSortAsync(_serverSortOptions[value]);
            }

            return;
        }

        ApplyClientSort(value);
    }

    private async Task ApplyServerSortAsync(PlaylistSortOption option)
    {
        try
        {
            if (!await _writeClient.ApplyPlaylistEditEndpointAsync(option.EditEndpointJson))
            {
                throw new InvalidOperationException("서버가 정렬 변경을 수락하지 않았습니다.");
            }

            await LoadAsync(BrowseId, bypassCache: true);
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Error, "정렬 변경 실패", ex.Message);
            SyncSortSelectionToServer();
        }
    }

    private void SyncSortSelectionToServer()
    {
        _syncingSort = true;
        try
        {
            SelectedSortIndex = Math.Max(0, _serverSortOptions.ToList().FindIndex(static o => o.IsSelected));
        }
        finally
        {
            _syncingSort = false;
        }
    }

    /// <summary>Sorts the loaded rows by title / artist / album; 0 restores the server order.</summary>
    private void ApplyClientSort(int index)
    {
        _unsortedOrder ??= Tracks.ToList();
        IEnumerable<TrackItemViewModel> ordered = index switch
        {
            1 => _unsortedOrder.OrderBy(static t => t.Title, StringComparer.CurrentCultureIgnoreCase),
            2 => _unsortedOrder.OrderBy(static t => t.ArtistOnly, StringComparer.CurrentCultureIgnoreCase),
            3 => _unsortedOrder.OrderBy(static t => t.AlbumTitle, StringComparer.CurrentCultureIgnoreCase),
            _ => _unsortedOrder
        };

        var rows = ordered.ToList();
        if (index <= 0)
        {
            _unsortedOrder = null;
        }

        Tracks.Clear();
        foreach (var row in rows)
        {
            Tracks.Add(row);
        }

        RenumberTracks();
    }

    /// <summary>A mood chip reloads the list filtered; picking the selected chip again clears it.</summary>
    public async Task ApplyFilterChipAsync(MoodChipViewModel chip)
    {
        if (chip.IsSelected || string.IsNullOrWhiteSpace(chip.BrowseParams))
        {
            await LoadAsync(BrowseId, bypassCache: true);
            return;
        }

        IsLoading = true;
        try
        {
            var page = await _innerTube.GetCollectionDetailAsync(BrowseId, continuation: chip.BrowseParams);
            _trackListGeneration++;
            _continuationToken = page.ContinuationToken;
            HasMore = !string.IsNullOrWhiteSpace(_continuationToken);
            RebuildTrackRows(page.Tracks);
            foreach (var other in FilterChips)
            {
                other.IsSelected = ReferenceEquals(other, chip);
            }

            _chipActive = true;
            _syncingSort = true;
            try
            {
                SelectedSortIndex = _serverSort ? SelectedSortIndex : 0;
            }
            finally
            {
                _syncingSort = false;
            }

            OnPropertyChanged(nameof(CanReorder));
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Error, "필터 적용 실패", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ShowSuggestions(BrowseFeedPage page)
    {
        var shelf = page.Sections.FirstOrDefault(static s => s.Items.Any(static i => i.Track is not null));
        Suggestions.Clear();
        if (shelf is not null)
        {
            SuggestionsTitle = string.IsNullOrWhiteSpace(shelf.Title) ? "추천" : shelf.Title;
            _suggestionsReload = shelf.ReloadContinuation ?? _suggestionsReload;
            var have = Tracks.Select(static t => t.VideoId).ToHashSet(StringComparer.Ordinal);
            foreach (var item in shelf.Items)
            {
                if (item.Track is { } track && !have.Contains(track.VideoId))
                {
                    Suggestions.Add(new TrackItemViewModel(track, isPlaying: track.VideoId == _playerBar.CurrentTrackVideoId));
                }
            }
        }

        HasSuggestions = Suggestions.Count > 0;
    }

    [RelayCommand]
    private async Task RefreshSuggestionsAsync()
    {
        if (string.IsNullOrWhiteSpace(_suggestionsReload))
        {
            return;
        }

        try
        {
            ShowSuggestions(await _innerTube.GetBrowseContinuationAsync(_suggestionsReload));
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Error, "추천 새로고침 실패", ex.Message);
        }
    }

    /// <summary>"+" on a suggestion: add it to this playlist and move it into the track list.</summary>
    public async Task AddSuggestionAsync(TrackItemViewModel item)
    {
        if (!IsOwnedPlaylist || _detail?.PlaylistId is not { } playlistId)
        {
            return;
        }

        try
        {
            var result = await _writeClient.AddTrackToPlaylistAsync(playlistId, item.VideoId);
            if (!result.Succeeded)
            {
                _shell.ShowBanner(InfoBarSeverity.Warning, "추가하지 못함", $"'{item.Title}' 곡을 추가할 수 없습니다.");
                return;
            }

            Suggestions.Remove(item);
            HasSuggestions = Suggestions.Count > 0;
            var track = item.Track with { SetVideoId = result.AddedSetVideoId };
            Tracks.Add(new TrackItemViewModel(track, indexNumber: Tracks.Count + 1, canRemoveFromPlaylist: true));
            UpdateSummaryStats();
            _shell.ShowBanner(InfoBarSeverity.Success, "재생목록에 추가됨", $"'{item.Title}' 곡을 추가했습니다.");
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Error, "재생목록 추가 실패", ex.Message);
        }
    }

    private async Task LoadSuggestionsAsync(CollectionDetail detail, CancellationToken token)
    {
        Suggestions.Clear();
        HasSuggestions = false;
        _suggestionsReload = null;
        if (!IsOwnedPlaylist || string.IsNullOrWhiteSpace(detail.SuggestionsContinuation))
        {
            return;
        }

        try
        {
            var page = await _innerTube.GetBrowseContinuationAsync(detail.SuggestionsContinuation, token);
            if (!token.IsCancellationRequested)
            {
                ShowSuggestions(page);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagLog.Write("Collection", $"Suggestions failed: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private void CopyLink()
    {
        var url = _detail?.PlaylistId is { Length: > 0 } playlistId && !_detail.IsAlbum
            ? $"https://music.youtube.com/playlist?list={Uri.EscapeDataString(playlistId)}"
            : $"https://music.youtube.com/browse/{Uri.EscapeDataString(BrowseId)}";
        Boombox.Views.Helpers.LinkClipboard.Copy(url);
        _shell.ShowBanner(InfoBarSeverity.Success, "링크 복사됨", $"'{Title}' 링크를 클립보드에 복사했습니다.");
    }

    public void OpenCard(BrowseCardViewModel card) => _shell.OpenBrowseItem(card.Item);

    public void OpenSectionMore(BrowseSectionViewModel section)
    {
        if (!string.IsNullOrWhiteSpace(section.MoreBrowseId))
        {
            _shell.OpenBrowseItem(new BrowseItem(BrowseItemKind.Category, section.Title, BrowseId: section.MoreBrowseId, BrowseParams: section.MoreParams));
        }
    }

    public Task PlaySectionAsync(BrowseSectionViewModel section)
    {
        var tracks = section.Tracks.Select(static t => t.Track).ToList();
        return tracks.Count == 0 ? Task.CompletedTask : _shell.PlayTracksQueueWithFeedbackAsync(tracks, 0, section.Title);
    }

    public Task PlaySingleAsync(TrackItemViewModel item) => _shell.PlaySingleTrackWithFeedbackAsync(item.Track);

    public void ReportError(string title, string message)
        => _shell.ShowBanner(InfoBarSeverity.Error, title, message);

    [RelayCommand]
    private async Task PlayAllAsync()
    {
        if (Tracks.Count == 0)
        {
            return;
        }

        await _shell.PlayTracksQueueWithFeedbackAsync(Tracks.Select(static t => t.Track).ToList(), 0, Title, _detail?.PlaylistId);
    }

    [RelayCommand]
    private async Task ShufflePlayAsync()
    {
        if (Tracks.Count == 0)
        {
            return;
        }

        var shuffled = Tracks.Select(static t => t.Track).OrderBy(_ => Random.Shared.Next()).ToList();
        await _shell.PlayTracksQueueWithFeedbackAsync(shuffled, 0, Title, _detail?.PlaylistId);
    }

    [RelayCommand]
    private void OpenAuthor()
    {
        if (!string.IsNullOrWhiteSpace(AuthorBrowseId))
        {
            _shell.OpenArtist(AuthorBrowseId, AuthorName);
        }
    }

    public async Task PlayTrackAsync(TrackItemViewModel item)
    {
        var idx = Tracks.IndexOf(item);
        if (idx >= 0)
        {
            await _shell.PlayTracksQueueWithFeedbackAsync(Tracks.Select(static t => t.Track).ToList(), idx, Title, _detail?.PlaylistId);
        }
    }

    public async Task ToggleLikeTrackAsync(TrackItemViewModel item)
    {
        try
        {
            await App.CurrentApp.Services.GetRequiredService<TrackLikeService>().SetLikedAsync(item.VideoId, !item.IsLiked);
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Error, "좋아요 변경 실패", ex.Message);
        }
    }

    private void RenumberTracks()
    {
        for (var i = 0; i < Tracks.Count; i++)
        {
            Tracks[i].IndexNumber = i + 1;
        }
    }

    public async Task RemoveTrackFromPlaylistAsync(TrackItemViewModel item)
    {
        if (!IsOwnedPlaylist || _detail?.PlaylistId is null || string.IsNullOrWhiteSpace(item.SetVideoId))
        {
            return;
        }

        try
        {
            var ok = await _writeClient.RemoveTrackFromPlaylistAsync(_detail.PlaylistId, item.VideoId, item.SetVideoId);
            if (ok)
            {
                Tracks.Remove(item);
                RenumberTracks();
                UpdateSummaryStats();
                _shell.ShowBanner(InfoBarSeverity.Success, "곡 제거됨", $"'{item.Title}' 곡을 재생목록에서 제거했습니다.");
            }
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Error, "곡 제거 실패", ex.Message);
        }
    }

    /// <summary>Drag-and-drop: moves <paramref name="item"/> to the position of <paramref name="target"/>.</summary>
    public Task MoveTrackToAsync(TrackItemViewModel item, TrackItemViewModel target)
    {
        var from = Tracks.IndexOf(item);
        var to = Tracks.IndexOf(target);
        return from < 0 || to < 0 || from == to || !CanReorder
            ? Task.CompletedTask
            : MoveTrackInPlaylistAsync(item, to - from);
    }

    public async Task MoveTrackInPlaylistAsync(TrackItemViewModel item, int delta)
    {
        if (!IsOwnedPlaylist || _detail?.PlaylistId is null || string.IsNullOrWhiteSpace(item.SetVideoId))
        {
            return;
        }

        var oldIndex = Tracks.IndexOf(item);
        var newIndex = oldIndex + delta;
        if (oldIndex < 0 || newIndex < 0 || newIndex >= Tracks.Count)
        {
            return;
        }

        Tracks.Move(oldIndex, newIndex);
        RenumberTracks();
        var successorSetVideoId = newIndex + 1 < Tracks.Count ? Tracks[newIndex + 1].SetVideoId : null;

        try
        {
            var ok = await _writeClient.MoveTrackInPlaylistAsync(_detail.PlaylistId, item.SetVideoId, successorSetVideoId);
            if (!ok)
            {
                Tracks.Move(newIndex, oldIndex);
                RenumberTracks();
                _shell.ShowBanner(InfoBarSeverity.Warning, "순서 변경 실패", "서버에서 순서 변경을 수락하지 않았습니다.");
            }
        }
        catch (Exception ex)
        {
            Tracks.Move(newIndex, oldIndex);
            RenumberTracks();
            _shell.ShowBanner(InfoBarSeverity.Error, "순서 변경 실패", ex.Message);
        }
    }

    public async Task<bool> UpdatePlaylistMetadataAsync(string newTitle, string newDescription, string privacyStatus)
    {
        if (!IsOwnedPlaylist || _detail?.PlaylistId is null)
        {
            return false;
        }

        try
        {
            var ok = await _writeClient.UpdatePlaylistMetadataAsync(_detail.PlaylistId, newTitle, newDescription, privacyStatus);
            if (ok)
            {
                Title = newTitle;
                Description = newDescription;
                _detail = _detail with { PrivacyStatus = privacyStatus };
                OnPropertyChanged(nameof(PrivacyStatus));
                await _shell.LoadUserPlaylistsAsync(forceRefresh: true);
                _shell.ShowBanner(InfoBarSeverity.Success, "재생목록 수정", "재생목록 정보를 업데이트했습니다.");
            }

            return ok;
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Error, "재생목록 수정 실패", ex.Message);
            return false;
        }
    }

    public async Task<bool> DeletePlaylistAsync()
    {
        if (!IsOwnedPlaylist || _detail?.PlaylistId is null)
        {
            return false;
        }

        try
        {
            await _writeClient.DeletePlaylistAsync(_detail.PlaylistId);
            await _shell.LoadUserPlaylistsAsync(forceRefresh: true);
            _shell.ShowBanner(InfoBarSeverity.Success, "재생목록 삭제", $"'{Title}' 재생목록을 삭제했습니다.");
            _shell.NavigateTo("library");
            return true;
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Error, "재생목록 삭제 실패", ex.Message);
            return false;
        }
    }

    private void RebuildTrackRows(IReadOnlyList<Track> tracks)
    {
        _unsortedOrder = null;
        var playingId = _playerBar.CurrentTrackVideoId;
        Tracks.Clear();
        var idx = 1;
        foreach (var track in tracks)
        {
            Tracks.Add(new TrackItemViewModel(
                track,
                isPlaying: string.Equals(track.VideoId, playingId, StringComparison.Ordinal),
                indexNumber: idx++,
                canRemoveFromPlaylist: IsOwnedPlaylist));
        }

        UpdateSummaryStats();
    }

    private void UpdateSummaryStats()
    {
        var totalDuration = TimeSpan.FromSeconds(Tracks.Sum(static t => t.Track.Duration.TotalSeconds));
        var durationStr = totalDuration > TimeSpan.Zero ? $" · 총 {UiFormat.FormatTime(totalDuration)}" : string.Empty;
        SummaryStats = $"{Tracks.Count}곡" + (HasMore ? "+" : string.Empty) + durationStr;
    }

    private void OnPlayerBarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.Equals(e.PropertyName, nameof(PlayerBarViewModel.CurrentTrackVideoId), StringComparison.Ordinal))
        {
            return;
        }

        var playingId = _playerBar.CurrentTrackVideoId;
        foreach (var item in Tracks.Concat(Suggestions))
        {
            item.IsPlaying = string.Equals(item.VideoId, playingId, StringComparison.Ordinal);
        }
    }
}
