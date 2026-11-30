using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace Boombox.Views.Pages;

public sealed partial class ExplorePage : Page
{
    public ExploreViewModel ViewModel { get; }

    public ExplorePage()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<ExploreViewModel>();
        InitializeComponent();
        Unloaded += ExplorePage_Unloaded;
        PageRefresh.Attach(PageRefreshContainer, ViewModel.RefreshAsync);
        InfiniteScrollTrigger.Attach(
            PageScrollViewer,
            canLoad: () => ViewModel.HasMore && !ViewModel.IsLoading && !ViewModel.IsLoadingMore,
            loadAsync: () => ViewModel.LoadMoreCommand.ExecuteAsync(null));
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is BrowseCategoryNavigationArgs args)
        {
            _ = ViewModel.LoadAsync(args.BrowseId, args.BrowseParams, args.Title);
        }
        else
        {
            _ = ViewModel.LoadAsync();
        }
    }

    private void ExplorePage_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.Detach();
    }

    private void BrowseCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowseCardViewModel card })
        {
            ViewModel.OpenCard(card);
        }
    }

    private void Carousel_CardClicked(object? sender, BrowseCardViewModel card)
    {
        ViewModel.OpenCard(card);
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

    private void SectionCarousel_MoreClicked(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseSectionViewModel section })
        {
            ViewModel.OpenSectionMore(section);
        }
    }

    private async void PageChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MoodChipViewModel chip })
        {
            await ViewModel.SelectPageChipAsync(chip);
        }
    }

}
