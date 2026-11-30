using Boombox.Controls;
using Boombox.Core.Models;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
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

    private async void SectionCarousel_MoreClicked(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseSectionViewModel section })
        {
            await ViewModel.ShowSectionAsync(section);
        }
    }

    public static SkeletonLayout SkeletonLayoutFor(bool isAllFilter)
        => isAllFilter ? SkeletonLayout.Feed : SkeletonLayout.TrackList;

    public static CornerRadius RowArtworkCornerRadius(bool isArtist)
        => new(isArtist ? 24 : 4);

    public static CornerRadius TopResultCornerRadius(BrowseCardViewModel? card)
        => new(card?.Kind == BrowseItemKind.Artist ? 44 : 8);
}
