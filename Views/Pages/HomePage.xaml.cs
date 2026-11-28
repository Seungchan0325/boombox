using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Boombox.Views.Pages;

public sealed partial class HomePage : Page
{
    public HomeViewModel ViewModel { get; }

    public HomePage()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<HomeViewModel>();
        InitializeComponent();

        Loaded += HomePage_Loaded;
        Unloaded += HomePage_Unloaded;
        HorizontalScrollGuard.Attach(MoodsScrollViewer, MoodsContentHost);
        InfiniteScrollTrigger.Attach(
            PageScrollViewer,
            canLoad: () => ViewModel.HasMore && !ViewModel.IsLoading && !ViewModel.IsLoadingMore,
            loadAsync: () => ViewModel.LoadMoreCommand.ExecuteAsync(null));
        PageRefresh.Attach(PageRefreshContainer, ViewModel.RefreshAsync);
    }

    private async void HomePage_Loaded(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnsureLoadedAsync();
    }

    private void HomePage_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.Detach();
    }

    private async void MoodChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MoodChipViewModel mood })
        {
            await ViewModel.SelectMoodAsync(mood);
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

    private void SectionCarousel_MoreClicked(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseSectionViewModel section })
        {
            ViewModel.OpenSectionMore(section);
        }
    }
}
