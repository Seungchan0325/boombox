using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace Boombox.Views.Pages;

public sealed partial class CollectionDetailPage : Page
{
    // Row being dragged to a new position (your own playlists only).
    private TrackItemViewModel? _draggedTrack;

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

    private void TrackRow_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TrackItemViewModel item } element)
        {
            var flyout = TrackContextMenuBuilder.Build(
                item,
                XamlRoot,
                onRemoveFromPlaylist: ViewModel.IsOwnedPlaylist ? ViewModel.RemoveTrackFromPlaylistAsync : null,
                onMoveInPlaylist: ViewModel.IsOwnedPlaylist ? ViewModel.MoveTrackInPlaylistAsync : null);
            ContextMenuPlacement.ShowFor(flyout, element, e);
        }
    }

    private async void SuggestionAdd_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItemViewModel item })
        {
            await ViewModel.AddSuggestionAsync(item);
        }
    }

    private async void CollectionChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MoodChipViewModel chip })
        {
            await ViewModel.ApplyFilterChipAsync(chip);
        }
    }

    private void TrackRow_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (!ViewModel.CanReorder || sender is not FrameworkElement { Tag: TrackItemViewModel item })
        {
            args.Cancel = true;
            return;
        }

        _draggedTrack = item;
        args.Data.RequestedOperation = DataPackageOperation.Move;
        args.Data.SetText(item.Title);
    }

    private void TrackRow_DragOver(object sender, DragEventArgs e)
    {
        if (_draggedTrack is not null && sender is FrameworkElement { Tag: TrackItemViewModel target } && !ReferenceEquals(target, _draggedTrack))
        {
            e.AcceptedOperation = DataPackageOperation.Move;
            e.DragUIOverride.Caption = "여기로 이동";
            e.DragUIOverride.IsGlyphVisible = false;
        }
        else
        {
            e.AcceptedOperation = DataPackageOperation.None;
        }
    }

    private async void TrackRow_Drop(object sender, DragEventArgs e)
    {
        var dragged = _draggedTrack;
        _draggedTrack = null;
        if (dragged is not null && sender is FrameworkElement { Tag: TrackItemViewModel target })
        {
            try
            {
                await ViewModel.MoveTrackToAsync(dragged, target);
            }
            catch (Exception ex)
            {
                ViewModel.ReportError("순서 변경 실패", ex.Message);
            }
        }
    }

    private void TrackRow_DropCompleted(UIElement sender, DropCompletedEventArgs args) => _draggedTrack = null;

    private async void RelatedTrackList_TrackClicked(object? sender, TrackItemViewModel item)
        => await ViewModel.PlaySingleAsync(item);

    private async void RelatedTrackList_PlayAllClicked(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseSectionViewModel section })
        {
            await ViewModel.PlaySectionAsync(section);
        }
    }

    private void RelatedCarousel_CardClicked(object? sender, BrowseCardViewModel card) => ViewModel.OpenCard(card);

    private void RelatedCarousel_MoreClicked(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseSectionViewModel section })
        {
            ViewModel.OpenSectionMore(section);
        }
    }

    private async void OfflineButton_Click(object sender, RoutedEventArgs e)
    {
        var browseId = ViewModel.BrowseId;
        ViewModel.IsOfflineBusy = true;
        try
        {
            // Both report their own errors.
            await (ViewModel.IsSavedOffline
                ? OfflineActions.RemoveCollectionAsync(browseId, ViewModel.Title, XamlRoot)
                : OfflineActions.SaveCollectionAsync(browseId, XamlRoot));
        }
        finally
        {
            ViewModel.IsOfflineBusy = false;
        }

        if (ViewModel.BrowseId == browseId)
        {
            ViewModel.IsSavedOffline = OfflineActions.IsCollectionSaved(browseId);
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
                initialDescription: ViewModel.Description,
                initialPrivacy: ViewModel.PrivacyStatus);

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
