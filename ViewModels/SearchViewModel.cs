using System.Collections.ObjectModel;
using System.ComponentModel;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Boombox.ViewModels;

/// <summary>
/// Search results: the unified "전체" view (top result card + result shelves) or one filter
/// (a single paged list). Filter chips come from the server's chip cloud when it sends one.
/// </summary>
public sealed partial class SearchViewModel : ObservableObject
{
    // Used until the first unified response provides the server's own chip cloud.
    private static readonly (string Label, string Params)[] FallbackFilters =
    [
        (Loc.Get("Search_FilterSongs"), "EgWKAQIIAWoMEAMQBBAJEAoQBRAV"),
        (Loc.Get("Search_FilterVideos"), "EgWKAQIQAWoMEAMQBBAJEAoQBRAV"),
        (Loc.Get("Search_FilterAlbums"), "EgWKAQIYAWoMEAMQBBAJEAoQBRAV"),
        (Loc.Get("Search_FilterArtists"), "EgWKAQIgAWoMEAMQBBAJEAoQBRAV"),
        (Loc.Get("Search_FilterCommunityPlaylists"), "EgeKAQQoAEABagwQAxAEEAkQChAFEBU="),
        (Loc.Get("Search_FilterFeaturedPlaylists"), "EgeKAQQoADgBagwQAxAEEAkQChAFEBU=")
    ];

    private static readonly string AllFilterLabel = Loc.Get("Common_All");

    private readonly IInnerTubeClient _innerTube;
    private readonly PlayerBarViewModel _playerBar;
    private readonly ShellViewModel _shell;

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _moreCts;
    private string? _continuation;
    private int _searchGeneration;
    private bool _hasServerChips;
    private SearchNavigationRequest? _navigationRequest;

    public ObservableCollection<MoodChipViewModel> Filters { get; } = [];

    /// <summary>Result sources: the catalog ("YT Music") or your library ("보관함").</summary>
    public ObservableCollection<MoodChipViewModel> SourceTabs { get; } = [];

    // Params of the selected non-catalog source (library search); null searches the catalog.
    private string? _sourceParams;

    [ObservableProperty]
    public partial bool HasSourceTabs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFilterChips))]
    [NotifyPropertyChangedFor(nameof(LibraryFilterLabel))]
    [NotifyPropertyChangedFor(nameof(ShowLibraryFilter))]
    public partial bool IsLibrarySource { get; set; }

    /// <summary>Filter chips apply to the catalog only.</summary>
    public bool ShowFilterChips => !IsLibrarySource;

    /// <summary>Label of the "전체" pill; on the library source it leads back from a shelf's "더보기".</summary>
    public string AllFilterText => AllFilterLabel;

    /// <summary>On the library source, the shelf whose "더보기" filter is applied (the catalog chips stay hidden).</summary>
    public string? LibraryFilterLabel => IsLibrarySource && SelectedFilterParams is { } selected
        ? Filters.FirstOrDefault(f => string.Equals(f.BrowseParams, selected, StringComparison.Ordinal))?.Label
        : null;

    public bool ShowLibraryFilter => LibraryFilterLabel is not null;

    // Unified ("전체") results.
    public ObservableCollection<BrowseSectionViewModel> Sections { get; } = [];
    public ObservableCollection<BrowseCardViewModel> TopResultRelated { get; } = [];

    // Filtered results: track rows for song/video filters, cards for everything else.
    public ObservableCollection<TrackItemViewModel> SongResults { get; } = [];
    public ObservableCollection<BrowseCardViewModel> BrowseItems { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAllFilter))]
    [NotifyPropertyChangedFor(nameof(LibraryFilterLabel))]
    [NotifyPropertyChangedFor(nameof(ShowLibraryFilter))]
    public partial string? SelectedFilterParams { get; set; }

    public bool IsAllFilter => SelectedFilterParams is null;

    [ObservableProperty]
    public partial string Query { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial bool HasMore { get; set; }

    // True while a search runs with nothing on screen yet; drives the loading skeleton.
    [ObservableProperty]
    public partial bool IsInitialLoading { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial string StatusCaption { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNotice))]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyDescription))]
    [NotifyPropertyChangedFor(nameof(EmptyActionLabel))]
    [NotifyPropertyChangedFor(nameof(HasEmptyAction))]
    public partial bool IsEmpty { get; set; }

    // No results: says where nothing was found (보관함, a filter) and offers the way out of it.
    public string EmptyTitle => IsLibrarySource ? Loc.Format("Search_EmptyLibraryFormat", Query)
        : SelectedFilterParams is not null ? Loc.Format("Search_EmptyFilterFormat", Query, SelectedFilterLabel)
        : Loc.Format("Search_EmptyFormat", Query);

    public string EmptyDescription => Loc.Get(IsLibrarySource ? "Search_EmptyLibraryHint"
        : SelectedFilterParams is not null ? "Search_EmptyFilterHint"
        : "Search_EmptyHint");

    public string EmptyActionLabel => IsLibrarySource ? Loc.Get("Search_EmptySearchCatalog")
        : SelectedFilterParams is not null ? Loc.Get("Search_EmptyShowAll")
        : string.Empty;

    public bool HasEmptyAction => EmptyActionLabel.Length > 0;

    private string SelectedFilterLabel => Filters.FirstOrDefault(static f => f.IsSelected)?.Label ?? string.Empty;

    [RelayCommand]
    private async Task RunEmptyActionAsync()
    {
        if (IsLibrarySource)
        {
            if (SourceTabs.FirstOrDefault(static t => t.BrowseParams is null) is { } catalog)
            {
                await SelectSourceAsync(catalog);
            }
        }
        else
        {
            await ClearFilterAsync();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTopResult))]
    [NotifyPropertyChangedFor(nameof(TopResultActionLabel))]
    [NotifyPropertyChangedFor(nameof(ShowTopResultOpenButton))]
    [NotifyPropertyChangedFor(nameof(TopResultBadge))]
    [NotifyPropertyChangedFor(nameof(TopResultSubtitleRuns))]
    [NotifyPropertyChangedFor(nameof(TopResultActionGlyph))]
    [NotifyPropertyChangedFor(nameof(TopResultRelatedHeader))]
    public partial BrowseCardViewModel? TopResult { get; set; }

    public bool HasTopResult => TopResult is not null;

    /// <summary>The type over the top result's title (아티스트, 노래, 앨범...), taken off its subtitle.</summary>
    public string TopResultBadge => TopResult is null ? string.Empty : SearchResultGroups.SplitTypeLabel(TopResult.Item).Label ?? string.Empty;

    public IReadOnlyList<TextLink> TopResultSubtitleRuns => TopResult is null ? Array.Empty<TextLink>() : SearchResultGroups.SplitTypeLabel(TopResult.Item).Details;

    public string TopResultActionGlyph => TopResult?.Kind is BrowseItemKind.Artist or BrowseItemKind.Category
        ? "\uE8A7" // Open in new window
        : "\uE768"; // Play

    /// <summary>Heading of the rows beside the top result: an artist's songs, or related items.</summary>
    public string TopResultRelatedHeader => Loc.Get(TopResult?.Kind == BrowseItemKind.Artist ? "Search_TopSongs" : "Search_Related");

    public bool HasTopResultRelated => TopResultRelated.Count > 0;

    /// <summary>Without rows beside it, the top result card takes the full width.</summary>
    public int TopResultColumnSpan => HasTopResultRelated ? 1 : 2;

    /// <summary>
    /// "자세히" next to the main button; hidden when the main button already opens the page (artists) and for
    /// songs and videos, which have no page of their own to open.
    /// </summary>
    public bool ShowTopResultOpenButton => TopResult?.Kind is not (null or BrowseItemKind.Artist or BrowseItemKind.Category or BrowseItemKind.Track);

    /// <summary>The top card's own play buttons (셔플 / 믹스), as the server lists them.</summary>
    public ObservableCollection<CardAction> TopResultActions { get; } = [];

    public async Task RunTopResultActionAsync(CardAction action)
    {
        if (!string.IsNullOrWhiteSpace(action.PlaylistId))
        {
            await _shell.PlayMixWithFeedbackAsync(action.PlaylistId, action.VideoId, action.Params);
        }
        else if (TopResult?.Track is { } track)
        {
            await _shell.PlaySingleTrackWithFeedbackAsync(track);
        }
    }

    public string TopResultActionLabel => TopResult?.Kind switch
    {
        BrowseItemKind.Artist or BrowseItemKind.Category => Loc.Get("Common_Open"),
        _ => Loc.Get("Common_Play")
    };

    [ObservableProperty]
    public partial bool HasSongResults { get; set; }

    [ObservableProperty]
    public partial bool HasSections { get; set; }

    [ObservableProperty]
    public partial bool HasBrowseItems { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCorrection))]
    public partial SearchCorrection? Correction { get; set; }

    public bool HasCorrection => Correction is not null;

    public string CorrectionText => Correction switch
    {
        { AutoCorrected: true } c => Loc.Format("Search_AutoCorrectedFormat", c.Query),
        { } c => Loc.Format("Search_DidYouMeanFormat", c.Query),
        _ => string.Empty
    };

    public string CorrectionActionText => Correction switch
    {
        { AutoCorrected: true, OriginalQuery: { Length: > 0 } original } => Loc.Format("Search_SearchForFormat", original),
        { AutoCorrected: false } c => Loc.Format("Search_SearchForFormat", c.Query),
        _ => string.Empty
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNotice))]
    public partial string? Notice { get; set; }

    /// <summary>The server's notice, unless the empty-state card already says there is nothing.</summary>
    public bool ShowNotice => !IsEmpty && !string.IsNullOrWhiteSpace(Notice);

    public SearchViewModel(IInnerTubeClient innerTube, PlayerBarViewModel playerBar, ShellViewModel shell)
    {
        _innerTube = innerTube;
        _playerBar = playerBar;
        _shell = shell;

        Query = string.Empty;
        StatusCaption = Loc.Get("Search_Prompt");
        ResetFilters(serverChips: null);

        _playerBar.PropertyChanged += OnPlayerBarPropertyChanged;
    }

    partial void OnCorrectionChanged(SearchCorrection? value)
    {
        OnPropertyChanged(nameof(CorrectionText));
        OnPropertyChanged(nameof(CorrectionActionText));
    }

    public void Detach()
    {
        _navigationRequest = null;
        _playerBar.PropertyChanged -= OnPlayerBarPropertyChanged;
        Interlocked.Exchange(ref _searchCts, null).CancelQuietly();
        Interlocked.Exchange(ref _moreCts, null).CancelQuietly();
    }

    /// <summary>
    /// Opens a navigation request, restoring its saved filter chip, result source and chip list
    /// on Back, Forward and Stage 2 tray restores while preserving one-shot auto-play on New only.
    /// </summary>
    public Task<bool> OpenAsync(SearchNavigationRequest request, bool allowAutoPlay)
    {
        _navigationRequest = request;
        var plan = SearchFilterState.ResolveOpen(request, allowAutoPlay, FallbackFilters[0].Params);
        ApplyRestoredState(plan.State);
        Query = request.Query.Trim();
        SyncNavigationState();
        return SearchAsync(request.Query, plan.AutoPlayFirst);
    }

    public SearchFilterState CaptureState()
    {
        var filterChips = Filters
            .Where(static c => !string.IsNullOrWhiteSpace(c.BrowseParams))
            .Select(static c => new MoodChip(c.Label, c.BrowseParams, c.IsSelected))
            .ToArray();
        var sourceTabs = SourceTabs.Count > 1
            ? SourceTabs.Select(static t => new SearchSourceTab(t.Label, t.BrowseParams, t.IsSelected)).ToArray()
            : null;
        return SearchFilterState.Create(SelectedFilterParams, _sourceParams, filterChips, _hasServerChips, sourceTabs);
    }

    private void SyncNavigationState()
    {
        if (_navigationRequest is not null)
        {
            _navigationRequest.State = CaptureState();
        }
    }

    private void ApplyRestoredState(SearchFilterState state)
    {
        _sourceParams = state.SourceParams;
        IsLibrarySource = state.IsLibrarySource;

        if (state.SourceTabs is { Count: > 1 } savedTabs &&
            SearchFilterState.ResolveSourceTabs(savedTabs, [], _sourceParams) is { } restoredTabs)
        {
            SetSourceTabs(restoredTabs);
        }
        else
        {
            SourceTabs.Clear();
            HasSourceTabs = false;
        }

        SelectedFilterParams = state.EffectiveFilterParams;
        PopulateFilters(state.FilterChips, hasServerChips: state.HasServerChips);
    }

    [RelayCommand]
    private async Task ClearFilterAsync()
    {
        if (SelectedFilterParams is null)
        {
            return;
        }

        SelectFilterChip(null);
        if (!string.IsNullOrWhiteSpace(Query))
        {
            await SearchAsync(Query);
        }
    }

    public async Task SelectSourceAsync(MoodChipViewModel source)
    {
        if (source.IsSelected)
        {
            return;
        }

        foreach (var tab in SourceTabs)
        {
            tab.IsSelected = ReferenceEquals(tab, source);
        }

        _sourceParams = source.BrowseParams;
        IsLibrarySource = source.BrowseParams is not null;
        SelectFilterChip(null);
        if (!string.IsNullOrWhiteSpace(Query))
        {
            await SearchAsync(Query);
        }
    }

    private void UpdateSourceTabs(IReadOnlyList<SearchSourceTab> tabs, bool unfiltered)
    {
        var current = SourceTabs
            .Select(static t => new SearchSourceTab(t.Label, t.BrowseParams, t.IsSelected))
            .ToArray();
        if (SearchFilterState.ResolveSourceTabs(tabs, current, _sourceParams) is not { } resolved)
        {
            if (unfiltered && _sourceParams is null && tabs.Count < 2 && SourceTabs.Count > 0)
            {
                // An unfiltered catalog response without tabs: drop the previous query's.
                SourceTabs.Clear();
                HasSourceTabs = false;
                SyncNavigationState();
            }

            return;
        }

        SetSourceTabs(resolved);
        SyncNavigationState();
    }

    private void SetSourceTabs(IReadOnlyList<SearchSourceTab> tabs)
    {
        SourceTabs.Clear();
        foreach (var tab in tabs)
        {
            SourceTabs.Add(new MoodChipViewModel(tab.Title, tab.Params, isSelected: tab.IsSelected, automationPrefix: "SearchSource"));
        }

        HasSourceTabs = SourceTabs.Count > 1;
    }

    public async Task SelectFilterAsync(MoodChipViewModel chip)
    {
        if (string.Equals(SelectedFilterParams, chip.BrowseParams, StringComparison.Ordinal))
        {
            return;
        }

        SelectFilterChip(chip.BrowseParams);
        if (!string.IsNullOrWhiteSpace(Query))
        {
            await SearchAsync(Query);
        }
    }

    /// <summary>"모두 보기" on a unified result shelf: switch to that shelf's filter.</summary>
    public async Task ShowSectionAsync(BrowseSectionViewModel section)
    {
        if (string.IsNullOrWhiteSpace(section.MoreSearchParams))
        {
            if (section.HasMore)
            {
                _shell.OpenBrowseItem(new BrowseItem(BrowseItemKind.Category, section.Title, BrowseId: section.MoreBrowseId, BrowseParams: section.MoreParams));
            }

            return;
        }

        if (Filters.All(f => !string.Equals(f.BrowseParams, section.MoreSearchParams, StringComparison.Ordinal)))
        {
            Filters.Add(new MoodChipViewModel(section.Title, section.MoreSearchParams, automationPrefix: "SearchFilter"));
        }

        SelectFilterChip(section.MoreSearchParams);
        await SearchAsync(Query);
    }

    public async Task<bool> SearchAsync(string query, bool autoPlayFirst = false)
    {
        var trimmed = query.Trim();
        if (!string.Equals(trimmed, Query, StringComparison.Ordinal))
        {
            // A new query starts on "전체" and the catalog source with the default chips again.
            Query = trimmed;
            _sourceParams = null;
            // The source tabs stay (on the catalog) until the response brings this query's tabs, so
            // the header doesn't collapse and pop back in while the results load.
            foreach (var tab in SourceTabs)
            {
                tab.IsSelected = tab.BrowseParams is null;
            }

            IsLibrarySource = false;
            SelectedFilterParams = null;
            ResetFilters(serverChips: null);
        }

        if (string.IsNullOrEmpty(trimmed))
        {
            ClearResults();
            StatusCaption = Loc.Get("Search_Prompt");
            return false;
        }

        // Search-and-play (e.g. --play-query) wants songs, not the unified view.
        if (autoPlayFirst)
        {
            SelectFilterChip(FallbackFilters[0].Params);
        }

        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _searchCts, cts).CancelQuietly();
        Interlocked.Exchange(ref _moreCts, null).CancelQuietly();
        var generation = ++_searchGeneration;

        ErrorMessage = null;
        IsLoading = true;
        IsInitialLoading = !HasAnyResults;
        IsEmpty = false;
        StatusCaption = Loc.Format("Search_SearchingFormat", trimmed);

        try
        {
            var filter = SelectedFilterParams;
            var page = await _innerTube.SearchAsync(trimmed, filter ?? _sourceParams, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested || generation != _searchGeneration)
            {
                return false;
            }

            ClearResults();
            ResultsReplaced?.Invoke(this, EventArgs.Empty);
            Correction = page.Correction;
            Notice = page.Notice;
            _continuation = page.ContinuationToken;
            HasMore = filter is not null && !string.IsNullOrWhiteSpace(_continuation);

            UpdateSourceTabs(page.SearchTabs, unfiltered: filter is null);
            if (filter is null)
            {
                if (!IsLibrarySource && !_hasServerChips && page.MoodChips.Count > 0)
                {
                    ResetFilters(page.MoodChips);
                }

                PopulateUnified(page);
            }
            else
            {
                AppendFiltered(page);
            }

            var count = Sections.Sum(static s => s.Items.Count) + SongResults.Count + BrowseItems.Count + (HasTopResult ? 1 : 0);
            IsEmpty = count == 0;
            // With no results the page itself says so (EmptyTitle).
            StatusCaption = count > 0 ? Loc.Format("Search_ResultsFormat", trimmed) : string.Empty;

            if (autoPlayFirst && FirstPlayableTrack() is { } first)
            {
                await _shell.PlaySingleTrackWithFeedbackAsync(first);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusCaption = Loc.Get("Search_Failed");
            return false;
        }
        finally
        {
            if (generation == _searchGeneration)
            {
                IsLoading = false;
                IsInitialLoading = false;
            }

            Interlocked.CompareExchange(ref _searchCts, null, cts);
            cts.Dispose();
        }
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (IsLoadingMore || IsLoading || !HasMore || string.IsNullOrWhiteSpace(_continuation) || SelectedFilterParams is null)
        {
            return;
        }

        IsLoadingMore = true;
        var generation = _searchGeneration;
        var requested = _continuation;
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _moreCts, cts).CancelQuietly();
        try
        {
            var page = await _innerTube.SearchAsync(Query, SelectedFilterParams, requested, cts.Token);
            if (cts.IsCancellationRequested || generation != _searchGeneration)
            {
                return;
            }

            var before = SongResults.Count + BrowseItems.Count;
            AppendFiltered(page);
            var added = SongResults.Count + BrowseItems.Count - before;

            _continuation = added == 0 || page.ContinuationToken == requested ? null : page.ContinuationToken;
            HasMore = !string.IsNullOrWhiteSpace(_continuation);
        }
        catch (OperationCanceledException)
        {
            // Page left or a new search started.
        }
        catch
        {
            if (generation == _searchGeneration)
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
    private Task ApplyCorrectionAsync()
    {
        if (Correction is not { } correction)
        {
            return Task.CompletedTask;
        }

        // Auto-corrected: search what the user actually typed. Suggestion: search the suggestion.
        // As a new search (like typing it): the title bar box shows it, and Back / Forward
        // return to the misspelled search and to this one.
        var target = correction.AutoCorrected ? correction.OriginalQuery : correction.Query;
        if (!string.IsNullOrWhiteSpace(target))
        {
            _shell.SubmitSearch(target);
        }

        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task ActivateTopResultAsync()
    {
        if (TopResult is not { } top)
        {
            return Task.CompletedTask;
        }

        if (top.Kind is BrowseItemKind.Artist or BrowseItemKind.Category)
        {
            _shell.OpenBrowseItem(top.Item);
            return Task.CompletedTask;
        }

        return _shell.PlayBrowseItemAsync(top.Item);
    }

    [RelayCommand]
    private void OpenTopResult()
    {
        if (TopResult is { } top)
        {
            _shell.OpenBrowseItem(top.Item);
        }
    }

    public Task PlayTrackAsync(Track track) => _shell.PlaySingleTrackWithFeedbackAsync(track);

    public async Task PlaySectionTracksAsync(BrowseSectionViewModel section, Track? startTrack = null)
    {
        var tracks = section.Tracks.Select(static t => t.Track).ToList();
        if (tracks.Count == 0)
        {
            return;
        }

        int? start = startTrack is null ? null : Math.Max(0, tracks.FindIndex(t => t.VideoId == startTrack.VideoId));
        await _shell.PlayTracksQueueWithFeedbackAsync(tracks, start);
    }

    public void OpenCard(BrowseCardViewModel card) => _shell.OpenBrowseItem(card.Item);

    private bool HasAnyResults => Sections.Count > 0 || SongResults.Count > 0 || BrowseItems.Count > 0 || HasTopResult;

    private Track? FirstPlayableTrack()
        => SongResults.FirstOrDefault()?.Track
           ?? TopResult?.Track
           ?? Sections.SelectMany(static s => s.Items).FirstOrDefault(static c => c.HasTrack)?.Track;

    private void PopulateUnified(BrowseFeedPage page)
    {
        var playingId = _playerBar.CurrentTrackVideoId;
        foreach (var section in page.Sections)
        {
            if (section.IsTopResult && TopResult is null)
            {
                TopResult = new BrowseCardViewModel(section.Items[0]);
                TopResultActions.Clear();
                foreach (var action in CardAction.BesidesPlayButton(section.CardActions, TopResultActionLabel))
                {
                    TopResultActions.Add(action);
                }

                foreach (var related in section.Items.Skip(1).Take(4))
                {
                    var card = new BrowseCardViewModel(related, createTrackRow: true);
                    if (card.TrackRow is { } row)
                    {
                        row.IsPlaying = string.Equals(row.VideoId, playingId, StringComparison.Ordinal);
                    }

                    TopResultRelated.Add(card);
                }

                OnPropertyChanged(nameof(HasTopResultRelated));
                OnPropertyChanged(nameof(TopResultColumnSpan));

                continue;
            }

            if (section.IsLooseRows)
            {
                // One list of every kind: split into groups (노래, 동영상, 앨범 · 재생목록, ...).
                var topId = TopResult?.Track?.VideoId ?? TopResult?.BrowseId;
                foreach (var group in SearchResultGroups.Split(section, Filters.Select(static f => f.BrowseParams), topId))
                {
                    Sections.Add(new BrowseSectionViewModel(group, maxItems: 24, playingVideoId: playingId));
                }

                continue;
            }

            Sections.Add(new BrowseSectionViewModel(section, maxItems: 24, playingVideoId: playingId));
        }

        HasSections = Sections.Count > 0;
    }

    private void AppendFiltered(BrowseFeedPage page)
    {
        var playingId = _playerBar.CurrentTrackVideoId;
        var items = page.Sections.SelectMany(static s => s.Items).ToList();
        var rows = items
            .Where(static i => i.Kind == BrowseItemKind.Track && i.Track is not null)
            .Select(i => new TrackItemViewModel(i.Track!, isPlaying: i.Track!.VideoId == playingId))
            .ToList();

        // Videos / episodes show 16:9 pictures when the list is all of them (decided on its first page).
        if (SongResults.Count == 0)
        {
            BrowseSectionViewModel.MarkWideThumbnails(rows);
        }
        else if (SongResults[0].UseWideThumbnail)
        {
            BrowseSectionViewModel.MarkWideThumbnails(rows);
            if (rows.Any(static r => !r.UseWideThumbnail))
            {
                rows.ForEach(static r => r.UseWideThumbnail = false);
            }
        }

        foreach (var row in rows)
        {
            SongResults.Add(row);
        }

        var cards = items.Where(static i => i.Kind != BrowseItemKind.Track || i.Track is null).ToList();
        foreach (var item in SearchResultGroups.WithoutSharedTypeLabel(cards))
        {
            BrowseItems.Add(new BrowseCardViewModel(item));
        }

        HasSongResults = SongResults.Count > 0;
        HasBrowseItems = BrowseItems.Count > 0;
        UpdateSongColumns();
    }

    /// <summary>A search (new query, filter or source) put new results in place of the old ones.</summary>
    public event EventHandler? ResultsReplaced;

    private double _songListWidth;

    /// <summary>
    /// Columns of the filtered song list (TrackItemViewModel.ListColumns): the album from 880 px, the
    /// play count as well from 1080 px. Videos and episodes stay one column.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSongColumns))]
    [NotifyPropertyChangedFor(nameof(HasPlaysColumn))]
    public partial int SongColumns { get; set; }

    public bool HasSongColumns => SongColumns > 0;

    public bool HasPlaysColumn => SongColumns >= 2;

    public void SetSongListWidth(double width)
    {
        _songListWidth = width;
        UpdateSongColumns();
    }

    private void UpdateSongColumns()
    {
        var columns = SongResults.Count == 0 || SongResults[0].UseWideThumbnail ? 0
            : _songListWidth >= 1080 && SongResults.Any(static r => r.HasPlayCount) ? 2
            : _songListWidth >= 880 ? 1
            : 0;
        SongColumns = columns;
        foreach (var row in SongResults)
        {
            row.ListColumns = columns;
        }
    }

    private void ResetFilters(IReadOnlyList<MoodChip>? serverChips)
    {
        PopulateFilters(serverChips, hasServerChips: serverChips is { Count: > 0 });
        SyncNavigationState();
    }

    private void PopulateFilters(IReadOnlyList<MoodChip>? chips, bool hasServerChips)
    {
        var built = SearchFilterState.BuildFilterChips(
            AllFilterLabel,
            FallbackFilters,
            chips,
            SelectedFilterParams,
            out var usedProvided);
        _hasServerChips = usedProvided && hasServerChips;

        Filters.Clear();
        foreach (var chip in built)
        {
            Filters.Add(new MoodChipViewModel(chip.Label, chip.Params, chip.IsSelected, automationPrefix: "SearchFilter"));
        }

        // The label is looked up in Filters, which a restore fills after selecting the filter.
        OnPropertyChanged(nameof(LibraryFilterLabel));
        OnPropertyChanged(nameof(ShowLibraryFilter));
    }

    private void SelectFilterChip(string? filterParams)
    {
        SelectedFilterParams = filterParams;
        foreach (var chip in Filters)
        {
            chip.IsSelected = string.Equals(chip.BrowseParams, filterParams, StringComparison.Ordinal);
        }

        SyncNavigationState();
    }

    private void ClearResults()
    {
        Sections.Clear();
        TopResultRelated.Clear();
        OnPropertyChanged(nameof(HasTopResultRelated));
        OnPropertyChanged(nameof(TopResultColumnSpan));
        SongResults.Clear();
        BrowseItems.Clear();
        TopResult = null;
        TopResultActions.Clear();
        Correction = null;
        Notice = null;
        HasSongResults = false;
        HasSections = false;
        HasBrowseItems = false;
        HasMore = false;
        IsEmpty = false;
        _continuation = null;
    }

    private void OnPlayerBarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.Equals(e.PropertyName, nameof(PlayerBarViewModel.CurrentTrackVideoId), StringComparison.Ordinal))
        {
            return;
        }

        var playingId = _playerBar.CurrentTrackVideoId;
        foreach (var item in SongResults.Concat(TopResultRelated.Select(static c => c.TrackRow).OfType<TrackItemViewModel>()))
        {
            item.IsPlaying = string.Equals(item.VideoId, playingId, StringComparison.Ordinal);
        }

        foreach (var section in Sections)
        {
            section.SyncPlayingTrack(playingId);
        }
    }
}
