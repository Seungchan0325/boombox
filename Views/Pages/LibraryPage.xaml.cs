using Boombox.Core;
using Boombox.Core.Models;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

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
            canLoad: () => !ViewModel.IsLoading && (ViewModel.IsLikedTab
                ? ViewModel.HasMoreLiked && !ViewModel.IsLoadingMoreLiked
                : ViewModel.HasMoreInTab && !ViewModel.IsLoadingMoreInTab),
            loadAsync: () => ViewModel.IsLikedTab
                ? ViewModel.LoadMoreLikedCommand.ExecuteAsync(null)
                : ViewModel.LoadMoreInTabCommand.ExecuteAsync(null));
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

    private async void TrackRow_TrackClicked(object? sender, TrackItemViewModel item)
    {
        if (ViewModel.IsSongsTab)
        {
            await ViewModel.PlaySongAsync(item);
        }
        else
        {
            await ViewModel.PlayLikedTrackAsync(item);
        }
    }

    private void MediaCard_CardClicked(object? sender, BrowseCardViewModel card) => ViewModel.OpenCard(card);

    private async void CreatePlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var result = await TrackContextMenuBuilder.ShowPlaylistDialogAsync(
            XamlRoot,
            dialogTitle: Loc.Get("Playlist_CreateTitle"),
            primaryButtonText: Loc.Get("Common_Create"));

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
