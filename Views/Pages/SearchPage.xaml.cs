using Boombox.Controls;
using Boombox.Core.Models;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        HorizontalScrollGuard.Attach(FiltersScrollViewer, FiltersRepeater);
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
            _ = ViewModel.SearchAsync(request.Query, request.AutoPlayFirst);
        }
        else if (e.Parameter is string query)
        {
            _ = ViewModel.SearchAsync(query);
        }
    }

    private void SearchPage_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.Detach();
    }

    private async void TopResultAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CardAction action })
        {
            await ViewModel.RunTopResultActionAsync(action);
        }
    }

    private async void SourceTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MoodChipViewModel source })
        {
            await ViewModel.SelectSourceAsync(source);
        }
    }

    private async void FilterPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MoodChipViewModel chip })
        {
            await ViewModel.SelectFilterAsync(chip);
        }
    }

    private void TrackCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItemViewModel item })
        {
            _ = ViewModel.PlayTrackAsync(item.Track);
        }
    }

    private void TrackCard_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TrackItemViewModel item } element)
        {
            var flyout = TrackContextMenuBuilder.Build(item, XamlRoot);
            ContextMenuPlacement.ShowFor(flyout, element, e);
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

    private async void SectionCarousel_MoreClicked(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseSectionViewModel section })
        {
            await ViewModel.ShowSectionAsync(section);
        }
    }

    // Matches the 148px artwork row of the browse grid.
    private const double BrowseArtworkRowHeight = 148;

    public static SkeletonLayout SkeletonLayoutFor(bool isAllFilter)
        => isAllFilter ? SkeletonLayout.Feed : SkeletonLayout.TrackList;

    public static double BrowseArtworkSize(bool isArtist)
        => isArtist ? BrowseArtworkRowHeight : double.NaN;

    public static CornerRadius BrowseArtworkCornerRadius(bool isArtist)
        => new(isArtist ? BrowseArtworkRowHeight / 2 : 6);

    public static CornerRadius RowArtworkCornerRadius(bool isArtist)
        => new(isArtist ? 20 : 4);

    public static CornerRadius TopResultCornerRadius(BrowseCardViewModel? card)
        => new(card?.Kind == BrowseItemKind.Artist ? 44 : 8);
}
