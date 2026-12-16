using System.Collections.Specialized;
using System.ComponentModel;
using Boombox.Controls;
using Boombox.Core.Models;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace Boombox.Views.Pages;

public sealed partial class SearchPage : Page
{
    public SearchViewModel ViewModel { get; }

    public SearchPage()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<SearchViewModel>();
        InitializeComponent();
        Unloaded += SearchPage_Unloaded;
        ViewModel.TopResultActions.CollectionChanged += TopResultActions_CollectionChanged;
        ViewModel.SourceTabs.CollectionChanged += SourceTabs_CollectionChanged;
        ViewModel.Filters.CollectionChanged += Filters_CollectionChanged;
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        HorizontalScrollGuard.Attach(FilterScrollViewer, FilterContentHost);
        _filterNavigation = ShelfKeyboardNavigation.Attach(FilterContentHost, FilterRepeater);
        SongResultsList.SizeChanged += SongResultsList_SizeChanged;
        ViewModel.ResultsReplaced += ViewModel_ResultsReplaced;
        // The chips' width changes without the viewport's (a new list): update the < > buttons then too.
        FilterRepeater.SizeChanged += (_, _) => UpdateFilterScrollButtons();
        InfiniteScrollTrigger.Attach(
            PageScrollViewer,
            canLoad: () => ViewModel.HasMore && !ViewModel.IsLoading && !ViewModel.IsLoadingMore,
            loadAsync: () => ViewModel.LoadMoreCommand.ExecuteAsync(null));
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        if (e.Parameter is SearchNavigationRequest request)
        {
            // Back, forward and tray restores rebuild the page from the same request (restoring its
            // filter/source state), while only a new navigation may auto-play.
            _ = ViewModel.OpenAsync(request, allowAutoPlay: e.NavigationMode == NavigationMode.New);
        }
        else if (e.Parameter is string query)
        {
            _ = ViewModel.SearchAsync(query);
        }
    }

    private void SearchPage_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.ResultsReplaced -= ViewModel_ResultsReplaced;
        ViewModel.SourceTabs.CollectionChanged -= SourceTabs_CollectionChanged;
        ViewModel.Filters.CollectionChanged -= Filters_CollectionChanged;
        ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        ViewModel.Detach();
    }

    private void TopResultActions_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Between the play (first) and details (last) buttons.
        while (TopResultButtons.Children.Count > 2)
        {
            TopResultButtons.Children.RemoveAt(1);
        }

        foreach (var action in ViewModel.TopResultActions)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            content.Children.Add(new FontIcon { FontSize = 13, Glyph = action.Glyph });
            content.Children.Add(new TextBlock { Text = action.Label });

            var button = new Button { Content = content, Tag = action };
            button.Click += TopResultAction_Click;
            AutomationProperties.SetAutomationId(button, "SearchTopActionButton");
            AutomationProperties.SetName(button, action.Label);
            TopResultButtons.Children.Insert(TopResultButtons.Children.Count - 1, button);
        }
    }

    private async void TopResultAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CardAction action })
        {
            await ViewModel.RunTopResultActionAsync(action);
        }
    }

    // --- Header: source tabs, filter line, library breadcrumb ---------------------------------------

    private readonly ShelfKeyboardNavigation _filterNavigation;
    private bool _syncingSourceTabs;

    private void SourceTabs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => SyncSourceTabs();

    /// <summary>SelectorBar has no ItemsSource: mirror the view model's tabs into its items.</summary>
    private void SyncSourceTabs()
    {
        _syncingSourceTabs = true;
        try
        {
            SourceSelectorBar.Items.Clear();
            foreach (var tab in ViewModel.SourceTabs)
            {
                var item = new SelectorBarItem { Text = tab.Label, Tag = tab };
                AutomationProperties.SetAutomationId(item, tab.AutomationId);
                SourceSelectorBar.Items.Add(item);
                if (tab.IsSelected)
                {
                    SourceSelectorBar.SelectedItem = item;
                }
            }
        }
        finally
        {
            _syncingSourceTabs = false;
        }
    }

    private async void SourceSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingSourceTabs && sender.SelectedItem is SelectorBarItem { Tag: MoodChipViewModel source })
        {
            await ViewModel.SelectSourceAsync(source);
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SearchViewModel.LibraryFilterLabel))
        {
            LibraryBreadcrumb.ItemsSource = ViewModel.LibraryFilterLabel is { } label
                ? new[] { ViewModel.AllFilterText, label }
                : null;
        }
        else if (e.PropertyName is nameof(SearchViewModel.SelectedFilterParams))
        {
            // The source tabs' selection can change in the view model (a new query starts on the catalog).
            SelectSourceTabItem();
        }
    }

    private void SelectSourceTabItem()
    {
        var selected = SourceSelectorBar.Items.FirstOrDefault(static i => i.Tag is MoodChipViewModel { IsSelected: true });
        if (selected is not null && !ReferenceEquals(SourceSelectorBar.SelectedItem, selected))
        {
            _syncingSourceTabs = true;
            SourceSelectorBar.SelectedItem = selected;
            _syncingSourceTabs = false;
        }
    }

    private void LibraryBreadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        // Only "전체" goes anywhere; the last item is the current view.
        if (args.Index == 0)
        {
            ViewModel.ClearFilterCommand.Execute(null);
        }
    }

    private void Filters_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            // A new list of chips starts at its first one.
            FilterScrollViewer.ChangeView(0, null, null, disableAnimation: true);
            _filterNavigation.Reset();
        }

        DispatcherQueue.TryEnqueue(UpdateFilterScrollButtons);
    }

    private void UpdateFilterScrollButtons()
    {
        ShelfScrollButtons.Update(FilterScrollViewer, FilterScrollLeftButton, FilterScrollRightButton, _filterNavigation);
        FilterScrollButtons.Visibility = FilterScrollRightButton.Visibility;
    }

    /// <summary>
    /// After a shelf's 더보기 the shelf (and its focused button) is gone: put focus on the filter that
    /// now shows instead of letting it fall to the player bar.
    /// </summary>
    private void FocusActiveFilter()
    {
        if (ViewModel.ShowLibraryFilter)
        {
            if (FocusManager.FindFirstFocusableElement(LibraryBreadcrumb) is Control first)
            {
                first.Focus(FocusState.Programmatic);
            }

            return;
        }

        var selected = ViewModel.Filters.FirstOrDefault(static f => f.IsSelected);
        if (selected is not null &&
            FilterRepeater.GetOrCreateElement(ViewModel.Filters.IndexOf(selected)) is Control chip)
        {
            chip.StartBringIntoView();
            chip.Focus(FocusState.Programmatic);
        }
    }

    private void FilterScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => UpdateFilterScrollButtons();

    private void FilterScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateFilterScrollButtons();

    private void FilterScrollLeftButton_Click(object sender, RoutedEventArgs e)
    {
        var step = FilterScrollViewer.ViewportWidth * 0.75;
        FilterScrollViewer.ChangeView(Math.Max(0.0, FilterScrollViewer.HorizontalOffset - step), null, null);
    }

    private void FilterScrollRightButton_Click(object sender, RoutedEventArgs e)
    {
        var step = FilterScrollViewer.ViewportWidth * 0.75;
        FilterScrollViewer.ChangeView(
            Math.Min(FilterScrollViewer.ScrollableWidth, FilterScrollViewer.HorizontalOffset + step), null, null);
    }

    private async void FilterPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MoodChipViewModel chip })
        {
            await ViewModel.SelectFilterAsync(chip);
        }
    }

    private async void TrackRow_TrackClicked(object? sender, TrackItemViewModel item)
        => await ViewModel.PlayTrackAsync(item.Track);

    private void RelatedSong_TrackClicked(object? sender, TrackItemViewModel item)
    {
        if (sender is FrameworkElement { Tag: BrowseCardViewModel card })
        {
            ViewModel.OpenCard(card);
        }
    }

    private void BrowseCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowseCardViewModel card })
        {
            ViewModel.OpenCard(card);
        }
    }

    private void BrowseCard_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseCardViewModel card } element
            && BrowseCardMenuBuilder.Build(card, XamlRoot) is { } flyout)
        {
            ContextMenuPlacement.ShowFor(flyout, element, e);
        }
    }

    private void BrowseCardMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowseCardViewModel card } button
            && BrowseCardMenuBuilder.Build(card, XamlRoot) is { } flyout)
        {
            flyout.ShowAt(button, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        }
    }

    private async void TrackListCarousel_TrackClicked(object? sender, TrackItemViewModel item)
    {
        await ViewModel.PlayTrackAsync(item.Track);
    }

    private async void TrackListCarousel_PlayAllClicked(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseSectionViewModel section })
        {
            await ViewModel.PlaySectionTracksAsync(section);
        }
    }

    private void Carousel_CardClicked(object? sender, BrowseCardViewModel card)
    {
        ViewModel.OpenCard(card);
    }

    // New results start at the top, not under the pinned header at the old offset.
    private void ViewModel_ResultsReplaced(object? sender, EventArgs e)
        => PageScrollViewer.ChangeView(null, 0, null, disableAnimation: true);

    private void SongResultsList_SizeChanged(object sender, SizeChangedEventArgs e) => ViewModel.SetSongListWidth(e.NewSize.Width);

    private void PageScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
        => HeaderDivider.Opacity = PageScrollViewer.VerticalOffset > 2 ? 1 : 0;

    private async void SectionPlayAll_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseSectionViewModel section })
        {
            await ViewModel.PlaySectionTracksAsync(section);
        }
    }

    private void SectionMore_Click(object sender, RoutedEventArgs e) => SectionCarousel_MoreClicked(sender, EventArgs.Empty);

    private async void SectionCarousel_MoreClicked(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseSectionViewModel section })
        {
            await ViewModel.ShowSectionAsync(section);
            if (!string.IsNullOrWhiteSpace(section.MoreSearchParams))
            {
                DispatcherQueue.TryEnqueue(FocusActiveFilter);
            }
        }
    }

    public static SkeletonLayout SkeletonLayoutFor(bool isAllFilter, string? filterParams)
        => isAllFilter ? SkeletonLayout.SearchResults
            : SearchResultGroups.IsCardFilter(filterParams) ? SkeletonLayout.CardGrid
            : SkeletonLayout.TrackList;

    /// <summary>The results on screen are about to be replaced (another filter or source is loading).</summary>
    public static double StaleOpacity(bool isLoading, bool isInitialLoading) => isLoading && !isInitialLoading ? 0.45 : 1;

    public static CornerRadius RowArtworkCornerRadius(bool isArtist)
        => new(isArtist ? 24 : 4);

    public static GridLength PlaysHeaderColumn(bool hasPlays) => new(hasPlays ? TrackRowControl.PlaysColumnWidth : 0);

    public static CornerRadius TopResultCornerRadius(BrowseCardViewModel? card)
        => new(card?.Kind == BrowseItemKind.Artist ? 44 : 8);
}
