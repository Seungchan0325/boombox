using System.Collections.ObjectModel;
using System.ComponentModel;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.ViewModels;

public sealed partial class ExploreViewModel : ObservableObject
{
    private readonly IInnerTubeClient _innerTube;
    private readonly PlayerBarViewModel _playerBar;
    private readonly ShellViewModel _shell;

    private const string ChartsBrowseId = "FEmusic_charts";

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _moreCts;
    private string? _continuation;
    private int _pageGeneration;
    private string? _chartCountry;
    private bool _suppressCountryChange;

    public ObservableCollection<BrowseCardViewModel> QuickCategories { get; } = [];

    /// <summary>Charts: countries the chart can be switched to.</summary>
    public ObservableCollection<ChartCountryOption> CountryOptions { get; } = [];

    [ObservableProperty]
    public partial bool HasCountryOptions { get; set; }

    [ObservableProperty]
    public partial int SelectedCountryIndex { get; set; } = -1;

    [ObservableProperty]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }
    public ObservableCollection<BrowseSectionViewModel> Sections { get; } = [];

    /// <summary>Cards of a page that is one grid ("more" pages), shown in rows instead of as a section.</summary>
    public ObservableCollection<BrowseCardViewModel> GridItems { get; } = [];

    [ObservableProperty]
    public partial bool HasGridItems { get; set; }

    /// <summary>The grid's own heading, if it has one. There is no stand-in: the page title is enough.</summary>
    [ObservableProperty]
    public partial string? GridTitle { get; set; }

    /// <summary>The shortcut buttons are only for the Explore root and its sub pages.</summary>
    [ObservableProperty]
    public partial bool HasShortcuts { get; set; }

    /// <summary>Browse id of the shortcut that covers this page.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNewReleasesOpen))]
    [NotifyPropertyChangedFor(nameof(IsChartsOpen))]
    [NotifyPropertyChangedFor(nameof(IsMoodsOpen))]
    public partial string? SelectedShortcut { get; set; }

    public bool IsNewReleasesOpen => SelectedShortcut == BrowsePages.NewReleases;
    public bool IsChartsOpen => SelectedShortcut == BrowsePages.Charts;
    public bool IsMoodsOpen => SelectedShortcut == BrowsePages.Moods;

    /// <summary>Server chips of a sub page (history: 음악 / 팟캐스트), each reloading it with its params.</summary>
    public ObservableCollection<MoodChipViewModel> PageChips { get; } = [];

    [ObservableProperty]
    public partial bool HasPageChips { get; set; }

    public async Task SelectPageChipAsync(MoodChipViewModel chip)
    {
        if (string.IsNullOrWhiteSpace(_lastBrowseId))
        {
            return;
        }

        // Picking the selected chip again goes back to the unfiltered page.
        await LoadAsync(_lastBrowseId, chip.IsSelected ? null : chip.BrowseParams, _lastTitleOverride);
    }

    private void UpdatePageChips(string browseId, string? browseParams, BrowseFeedPage page)
    {
        PageChips.Clear();
        if (!string.Equals(browseId, "FEmusic_explore", StringComparison.Ordinal))
        {
            foreach (var chip in page.MoodChips.Where(static c => !string.IsNullOrWhiteSpace(c.Params)))
            {
                var selected = chip.IsSelected || string.Equals(chip.Params, browseParams, StringComparison.Ordinal);
                PageChips.Add(new MoodChipViewModel(chip.Label, chip.Params, selected, automationPrefix: "ExploreChip"));
            }
        }

        HasPageChips = PageChips.Count > 0;
    }

    [ObservableProperty]
    public partial string PageTitle { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    // True while loading with nothing on screen yet (first load); drives the skeleton placeholder.
    [ObservableProperty]
    public partial bool IsInitialLoading { get; set; }

    [ObservableProperty]
    public partial bool HasQuickCategories { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    public ExploreViewModel(IInnerTubeClient innerTube, PlayerBarViewModel playerBar, ShellViewModel shell)
    {
        _innerTube = innerTube;
        _playerBar = playerBar;
        _shell = shell;
        PageTitle = Loc.Get("Common_Explore");

        // Keep the "now playing" highlight in the shelves current, as on Home.
        _playerBar.PropertyChanged += OnPlayerBarPropertyChanged;

        WeakReferenceMessenger.Default.Register<ExploreViewModel, HistoryEntryRemovedMessage>(
            this,
            static (page, message) => page.RemoveHistoryEntry(message.FeedbackToken));
    }

    private void RemoveHistoryEntry(string feedbackToken)
    {
        foreach (var section in Sections)
        {
            if (section.Tracks.FirstOrDefault(t => t.Track.FeedbackActions.Any(a => a.FeedbackToken == feedbackToken)) is not { } row)
            {
                continue;
            }

            section.RemoveTrack(row);
            if (section.Tracks.Count == 0)
            {
                Sections.Remove(section);
            }

            return;
        }
    }

    private void OnPlayerBarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerBarViewModel.CurrentTrackVideoId))
        {
            var playingId = _playerBar.CurrentTrackVideoId;
            foreach (var section in Sections)
            {
                section.SyncPlayingTrack(playingId);
            }
        }
    }

    private string _lastBrowseId = "FEmusic_explore";
    private string? _lastBrowseParams;
    private string? _lastTitleOverride;

    public void Detach()
    {
        _playerBar.PropertyChanged -= OnPlayerBarPropertyChanged;
        WeakReferenceMessenger.Default.UnregisterAll(this);
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();
        Interlocked.Exchange(ref _moreCts, null).CancelQuietly();
    }

    partial void OnSelectedCountryIndexChanged(int value)
    {
        if (_suppressCountryChange || value < 0 || value >= CountryOptions.Count)
        {
            return;
        }

        var code = CountryOptions[value].Code;
        if (!string.Equals(code, _chartCountry, StringComparison.Ordinal))
        {
            _chartCountry = code;
            _ = LoadAsync(ChartsBrowseId, null, _lastTitleOverride);
        }
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (IsLoadingMore || IsLoading || !HasMore || string.IsNullOrWhiteSpace(_continuation))
        {
            return;
        }

        IsLoadingMore = true;
        var generation = _pageGeneration;
        var requested = _continuation;
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _moreCts, cts).CancelQuietly();
        try
        {
            var page = await _innerTube.GetBrowseFeedAsync(_lastBrowseId, continuation: requested, cancellationToken: cts.Token);
            if (generation != _pageGeneration || cts.IsCancellationRequested)
            {
                return;
            }

            var added = AppendSections(page, mergeIntoLast: true);
            _continuation = added == 0 || page.ContinuationToken == requested ? null : page.ContinuationToken;
            HasMore = !string.IsNullOrWhiteSpace(_continuation);
        }
        catch (OperationCanceledException)
        {
            // Page left or reloaded.
        }
        catch
        {
            if (generation == _pageGeneration)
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

    /// <summary>Pull-to-refresh: reload the current explore / category page, bypassing the feed cache.</summary>
    public Task RefreshAsync() =>
        LoadAsync(_lastBrowseId, _lastBrowseParams, _lastTitleOverride, bypassCache: true);

    /// <param name="args">Null for the Explore root.</param>
    public Task OpenAsync(BrowseCategoryNavigationArgs? args)
    {
        HasShortcuts = BrowsePages.SectionOf(args?.BrowseId, args?.OpenedFrom ?? AppSection.None) == AppSection.Explore;
        SelectedShortcut = BrowsePages.ShortcutOf(args?.BrowseId);
        return args is null ? LoadAsync() : LoadAsync(args.BrowseId, args.BrowseParams, args.Title);
    }

    private async Task LoadAsync(
        string browseId = "FEmusic_explore",
        string? browseParams = null,
        string? titleOverride = null,
        bool bypassCache = false)
    {
        if (!string.Equals(browseId, ChartsBrowseId, StringComparison.Ordinal))
        {
            _chartCountry = null;
        }

        _lastBrowseId = browseId;
        _lastBrowseParams = browseParams;
        _lastTitleOverride = titleOverride;
        _pageGeneration++;
        _continuation = null;
        HasMore = false;
        Interlocked.Exchange(ref _moreCts, null).CancelQuietly();

        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        PageTitle = !string.IsNullOrWhiteSpace(titleOverride) ? titleOverride : Loc.Get("Common_Explore");
        ErrorMessage = null;
        IsLoading = true;
        IsInitialLoading = Sections.Count == 0 && QuickCategories.Count == 0 && GridItems.Count == 0;

        try
        {
            var page = string.Equals(browseId, ChartsBrowseId, StringComparison.Ordinal)
                ? await _innerTube.GetChartsAsync(_chartCountry, bypassCache, cts.Token)
                : await _innerTube.GetBrowseFeedAsync(browseId, browseParams, bypassCache: bypassCache, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            QuickCategories.Clear();
            GridItems.Clear();
            GridTitle = null;
            Sections.Clear();
            AppendSections(page, mergeIntoLast: false);
            UpdateCountryOptions(page);
            UpdatePageChips(browseId, browseParams, page);
            _continuation = page.ContinuationToken;
            HasMore = !string.IsNullOrWhiteSpace(_continuation);
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded load.
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            _shell.ShowBanner(InfoBarSeverity.Error, Loc.Get("Explore_LoadFailedTitle"), ex.Message);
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

    /// <summary>
    /// Opens the same page as one of the shortcut buttons at the top (see ExplorePage.xaml).
    /// Params are ignored: the charts link's only say it was opened from FEmusic_explore.
    /// </summary>
    private static bool IsShortcut(BrowseItem item)
        => item.BrowseId is "FEmusic_new_releases" or "FEmusic_charts" or "FEmusic_moods_and_genres";

    /// <summary>Adds a page's sections; returns how many items were added.</summary>
    private int AppendSections(BrowseFeedPage page, bool mergeIntoLast)
    {
        // The explore landing page is a set of previews; drill-down pages (charts, categories,
        // "more", history) show everything instead of the 24-item preview cut.
        var isLanding = string.Equals(_lastBrowseId, "FEmusic_explore", StringComparison.Ordinal);
        var maxItems = isLanding ? 24 : 500;
        var playingId = _playerBar.CurrentTrackVideoId;
        var added = 0;

        foreach (var section in page.Sections)
        {
            // Titled button groups (분위기 및 장르 and the groups on its own page) are sections with
            // a heading; only an untitled group of links goes in the quick links at the top.
            var isQuickLinks = section.Layout == BrowseSectionLayout.CategoryGrid
                ? string.IsNullOrWhiteSpace(section.Title)
                : section.Items.All(static i => i.Kind == BrowseItemKind.Category);
            if (isQuickLinks && QuickCategories.Count == 0 && !mergeIntoLast)
            {
                // The explore page also sends links to the pages the shortcut buttons open.
                foreach (var cat in section.Items.Where(static i => !IsShortcut(i)))
                {
                    QuickCategories.Add(new BrowseCardViewModel(cat));
                }

                added += section.Items.Count;
                continue;
            }

            // Either the whole page is one grid, or this is the next part of that grid.
            var isPageGrid = section.Layout == BrowseSectionLayout.CardGrid && !isLanding &&
                (!mergeIntoLast || (HasGridItems && Sections.Count == 0 && string.IsNullOrWhiteSpace(section.Title)));
            if (isPageGrid)
            {
                GridTitle ??= section.Title;
                foreach (var item in section.Items)
                {
                    GridItems.Add(new BrowseCardViewModel(item));
                }

                added += section.Items.Count;
                continue;
            }

            // A continuation page carries the next items of the last shelf (no title): show them
            // as a further block under the same heading.
            var title = mergeIntoLast && string.IsNullOrWhiteSpace(section.Title) && Sections.Count > 0
                ? Sections[^1].Title
                : section.Title;
            Sections.Add(new BrowseSectionViewModel(section with { Title = title }, maxItems: maxItems, playingVideoId: playingId, maxTrackListItems: maxItems));
            added += section.Items.Count;
        }

        HasQuickCategories = QuickCategories.Count > 0;
        HasGridItems = GridItems.Count > 0;
        return added;
    }

    private void UpdateCountryOptions(BrowseFeedPage page)
    {
        _suppressCountryChange = true;
        try
        {
            CountryOptions.Clear();
            foreach (var code in page.CountryOptions)
            {
                CountryOptions.Add(new ChartCountryOption(code));
            }

            var selected = _chartCountry ?? page.SelectedCountry;
            _chartCountry ??= page.SelectedCountry;
            SelectedCountryIndex = CountryOptions.ToList().FindIndex(c => c.Code == selected);
            HasCountryOptions = CountryOptions.Count > 0;
        }
        finally
        {
            _suppressCountryChange = false;
        }
    }

    /// <summary>
    /// Opens another page rather than loading it into this one, so back returns here, and the
    /// sidebar and a tray restore know which page is open.
    /// </summary>
    private void OpenPage(string browseId, string? browseParams, string title)
        => _shell.OpenBrowseItem(new BrowseItem(BrowseItemKind.Category, title, BrowseId: browseId, BrowseParams: browseParams));

    public void OpenShortcut(string browseId)
    {
        if (string.Equals(browseId, _lastBrowseId, StringComparison.Ordinal))
        {
            // Already open: load it again, e.g. after an error.
            _ = LoadAsync(_lastBrowseId, _lastBrowseParams, _lastTitleOverride);
            return;
        }

        var title = browseId switch
        {
            "FEmusic_new_releases" => Loc.Get("Explore_NewReleases"),
            "FEmusic_charts" => Loc.Get("Explore_Charts"),
            "FEmusic_moods_and_genres" => Loc.Get("Explore_Moods"),
            "FEmusic_history" => Loc.Get("Common_History"),
            _ => Loc.Get("Common_Explore")
        };

        OpenPage(browseId, null, title);
    }

    public void OpenCard(BrowseCardViewModel card)
    {
        _shell.OpenBrowseItem(card.Item);
    }

    public async Task PlayTrackAsync(Track track)
    {
        foreach (var section in Sections)
        {
            if (section.IsTrackList && section.Tracks.Any(t => string.Equals(t.VideoId, track.VideoId, StringComparison.Ordinal)))
            {
                var list = section.Tracks.Select(static t => t.Track).ToList();
                var idx = Math.Max(0, list.FindIndex(t => string.Equals(t.VideoId, track.VideoId, StringComparison.Ordinal)));
                await _shell.PlayTracksQueueWithFeedbackAsync(list, idx);
                return;
            }
        }

        await _shell.PlaySingleTrackWithFeedbackAsync(track, startRadio: true);
    }

    public async Task PlaySectionTracksAsync(BrowseSectionViewModel section)
    {
        var list = section.Tracks.Select(static t => t.Track).ToList();
        if (list.Count > 0)
        {
            await _shell.PlayTracksQueueWithFeedbackAsync(list, null);
        }
    }

    public void OpenSectionMore(BrowseSectionViewModel section)
    {
        if (!string.IsNullOrWhiteSpace(section.MoreBrowseId))
        {
            OpenPage(section.MoreBrowseId, section.MoreParams, section.Title);
        }
    }
}

/// <summary>A chart country; the name is localized from the code ("ZZ" is the global chart).</summary>
public sealed class ChartCountryOption(string code)
{
    public string Code { get; } = code;

    public string Name { get; } = code == "ZZ" ? Loc.Get("Explore_Global") : LocalizedName(code);

    private static string LocalizedName(string code)
    {
        // Windows' region names follow the display language (RegionInfo.DisplayName does not
        // reliably, e.g. it returned "Nederland" on a Korean system).
        try
        {
            return new Windows.Globalization.GeographicRegion(code).DisplayName;
        }
        catch (Exception)
        {
            return code;
        }
    }

    public override string ToString() => Name;
}
