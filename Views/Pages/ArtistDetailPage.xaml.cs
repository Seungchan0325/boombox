using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace Boombox.Views.Pages;

public sealed partial class ArtistDetailPage : Page
{
    public ArtistDetailViewModel ViewModel { get; }

    public ArtistDetailPage()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<ArtistDetailViewModel>();
        InitializeComponent();
        Unloaded += ArtistDetailPage_Unloaded;
        PageRefresh.Attach(PageRefreshContainer, ViewModel.RefreshAsync);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is ArtistNavigationArgs args)
        {
            _ = ViewModel.LoadAsync(args.BrowseId, args.NameHint);
        }
        else if (e.Parameter is string browseId)
        {
            _ = ViewModel.LoadAsync(browseId);
        }
    }

    private void ArtistDetailPage_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.Detach();
    }

    private async void TopSong_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItemViewModel item })
        {
            await ViewModel.PlaySongAsync(item);
        }
    }

    private void TopSong_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TrackItemViewModel item } element)
        {
            var flyout = TrackContextMenuBuilder.Build(item, XamlRoot);
            flyout.ShowAt(element, e.GetPosition(element));
            e.Handled = true;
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
