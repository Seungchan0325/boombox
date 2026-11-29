using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace Boombox.Views.Pages;

public sealed partial class CollectionDetailPage : Page
{
    public CollectionDetailViewModel ViewModel { get; }

    public CollectionDetailPage()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<CollectionDetailViewModel>();
        InitializeComponent();
        Unloaded += CollectionDetailPage_Unloaded;
        InfiniteScrollTrigger.Attach(
            PageScrollViewer,
            canLoad: () => ViewModel.HasMore && !ViewModel.IsLoading && !ViewModel.IsLoadingMore,
            loadAsync: () => ViewModel.LoadMoreCommand.ExecuteAsync(null));
        PageRefresh.Attach(PageRefreshContainer, ViewModel.RefreshAsync);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is CollectionNavigationArgs args)
        {
            _ = ViewModel.LoadAsync(args.BrowseId, args.TitleHint);
        }
        else if (e.Parameter is string browseId)
        {
            _ = ViewModel.LoadAsync(browseId);
        }
    }

    private void CollectionDetailPage_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.Detach();
    }

    private async void TrackRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItemViewModel item })
        {
            await ViewModel.PlayTrackAsync(item);
        }
    }

    private async void RowLikeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItemViewModel item })
        {
            await ViewModel.ToggleLikeTrackAsync(item);
        }
    }

    private void TrackRow_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TrackItemViewModel item } element)
        {
            var flyout = TrackContextMenuBuilder.Build(
                item,
                XamlRoot,
                onRemoveFromPlaylist: ViewModel.IsOwnedPlaylist ? ViewModel.RemoveTrackFromPlaylistAsync : null,
                onMoveInPlaylist: ViewModel.IsOwnedPlaylist ? ViewModel.MoveTrackInPlaylistAsync : null);
            flyout.ShowAt(element, e.GetPosition(element));
            e.Handled = true;
        }
    }

    private async void EditPlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        try
        {
            var result = await TrackContextMenuBuilder.ShowPlaylistDialogAsync(
                XamlRoot,
                dialogTitle: "재생목록 편집",
                primaryButtonText: "저장",
                initialTitle: ViewModel.Title,
                initialDescription: ViewModel.Description);

            if (result is { } edited)
            {
                await ViewModel.UpdatePlaylistMetadataAsync(edited.Title, edited.Description, edited.Privacy);
            }
        }
        catch (Exception ex)
        {
            // async void: an escaping exception would end the app.
            ViewModel.ReportError("재생목록 편집 실패", ex.Message);
        }
    }

    private async void DeletePlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var confirm = new ContentDialog
        {
            Title = "재생목록 삭제",
            Content = $"'{ViewModel.Title}' 재생목록을 영구적으로 삭제하시겠습니까?",
            PrimaryButtonText = "삭제",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Close
        };

        try
        {
            if (await DialogHost.ShowAsync(confirm, XamlRoot) == ContentDialogResult.Primary)
            {
                await ViewModel.DeletePlaylistAsync();
            }
        }
        catch (Exception ex)
        {
            ViewModel.ReportError("재생목록 삭제 실패", ex.Message);
        }
    }
}
