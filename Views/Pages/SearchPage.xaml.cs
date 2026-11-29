using Boombox.Controls;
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

    private async void FilterPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string filter })
        {
            await ViewModel.SelectFilterAsync(filter);
        }
    }

    private void TrackCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItemViewModel item })
        {
            _ = ViewModel.PlayTrackCommand.ExecuteAsync(item.Track);
        }
    }

    private void TrackCard_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TrackItemViewModel item } element)
        {
            var flyout = TrackContextMenuBuilder.Build(item, XamlRoot);
            flyout.ShowAt(element, e.GetPosition(element));
            e.Handled = true;
        }
    }

    private void BrowseCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowseCardViewModel card })
        {
            ViewModel.OpenCard(card);
        }
    }

    private void BrowseCard_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseCardViewModel card } element
            && BrowseCardMenuBuilder.Build(card, XamlRoot) is { } flyout)
        {
            flyout.ShowAt(element, e.GetPosition(element));
            e.Handled = true;
        }
    }

    // Matches the 148px artwork row of the browse grid.
    private const double BrowseArtworkRowHeight = 148;

    public static SkeletonLayout SkeletonLayoutFor(bool isSongsFilter)
        => isSongsFilter ? SkeletonLayout.TrackList : SkeletonLayout.CardGrid;

    public static double BrowseArtworkSize(bool isArtist)
        => isArtist ? BrowseArtworkRowHeight : double.NaN;

    public static CornerRadius BrowseArtworkCornerRadius(bool isArtist)
        => new(isArtist ? BrowseArtworkRowHeight / 2 : 6);
}
