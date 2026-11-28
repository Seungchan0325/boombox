using Boombox.Core.Models;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Boombox.Views.Pages;

public sealed partial class LibraryPage : Page
{
    public LibraryViewModel ViewModel { get; }

    public LibraryPage()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<LibraryViewModel>();
        InitializeComponent();
        InfiniteScrollTrigger.Attach(
            PageScrollViewer,
            canLoad: () => ViewModel.IsLikedTab && ViewModel.HasMoreLiked && !ViewModel.IsLoading && !ViewModel.IsLoadingMoreLiked,
            loadAsync: () => ViewModel.LoadMoreLikedCommand.ExecuteAsync(null));
        PageRefresh.Attach(PageRefreshContainer, ViewModel.RefreshAsync);

        Loaded += LibraryPage_Loaded;
        Unloaded += LibraryPage_Unloaded;
    }

    private async void LibraryPage_Loaded(object sender, RoutedEventArgs e)
    {
        await ViewModel.LoadActiveTabAsync();
    }

    private void LibraryPage_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.Detach();
    }

    private async void LibrarySelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is SelectorBarItem { Tag: string tab })
        {
            await ViewModel.SelectTabAsync(tab);
        }
    }

    private async void LikedTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItemViewModel item })
        {
            await ViewModel.PlayLikedTrackAsync(item);
        }
    }

    private void LikedTrack_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TrackItemViewModel item } element)
        {
            var flyout = TrackContextMenuBuilder.Build(item, XamlRoot);
            flyout.ShowAt(element, e.GetPosition(element));
            e.Handled = true;
        }
    }

    private void PlaylistCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PlaylistSummary playlist })
        {
            ViewModel.OpenPlaylist(playlist);
        }
    }

    private void BrowseCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowseCardViewModel card })
        {
            ViewModel.OpenCard(card);
        }
    }

    private async void CreatePlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var result = await TrackContextMenuBuilder.ShowPlaylistDialogAsync(
            XamlRoot,
            dialogTitle: "새 재생목록 만들기",
            primaryButtonText: "만들기");

        if (result is { } created)
        {
            var shell = App.CurrentApp.Services.GetRequiredService<ShellViewModel>();
            var newId = await shell.CreatePlaylistAsync(created.Title, created.Description, created.Privacy);
            if (!string.IsNullOrWhiteSpace(newId))
            {
                await ViewModel.LoadActiveTabAsync(forceRefresh: true);
            }
        }
    }
}
