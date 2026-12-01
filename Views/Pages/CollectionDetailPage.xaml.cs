using Boombox.Controls;
using Boombox.Core;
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

    private async void TrackRow_TrackClicked(object? sender, TrackItemViewModel item)
        => await ViewModel.PlayTrackAsync(item);

    private void TrackList_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is TrackRowControl row)
        {
            row.ShowIndex = ViewModel.IsAlbum;
            row.MenuFactory = BuildTrackMenu;
        }
    }

    private MenuFlyout BuildTrackMenu(TrackItemViewModel item) => TrackContextMenuBuilder.Build(
        item,
        XamlRoot,
        onRemoveFromPlaylist: ViewModel.IsOwnedPlaylist ? ConfirmRemoveTrackAsync : null,
        onMoveInPlaylist: ViewModel.IsOwnedPlaylist ? ViewModel.MoveTrackInPlaylistAsync : null,
        canMoveInPlaylist: ViewModel.CanMoveTrackInPlaylist);

    // Asks first instead of offering undo: adding a track back can fail (e.g. a removed video), and
    // returning it to its place takes a second request that can fail separately.
    private async Task ConfirmRemoveTrackAsync(TrackItemViewModel item)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var confirm = new ContentDialog
        {
            Title = Loc.Get("Playlist_RemoveTrack"),
            Content = new TextBlock
            {
                Text = Loc.Format("Playlist_TrackRemoveConfirmFormat", item.Title),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = Loc.Get("Playlist_TrackRemoveButton"),
            CloseButtonText = Loc.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close
        };

        try
        {
            if (await DialogHost.ShowAsync(confirm, XamlRoot) == ContentDialogResult.Primary)
            {
                await ViewModel.RemoveTrackFromPlaylistAsync(item);
            }
        }
        catch (Exception ex)
        {
            // The menu's click handler is async void: an escaping exception would end the app.
            ViewModel.ReportError(Loc.Get("Playlist_TrackRemoveFailedTitle"), ex.Message);
        }
    }

    private async void Suggestion_ActionClicked(object? sender, TrackItemViewModel item)
        => await ViewModel.AddSuggestionAsync(item);

    private async void CollectionChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MoodChipViewModel chip })
        {
            await ViewModel.ApplyFilterChipAsync(chip);
        }
    }

    private void TrackRow_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (!ViewModel.CanReorder || sender is not TrackRowControl { Item: { } item })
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
        if (_draggedTrack is not null && sender is TrackRowControl { Item: { } target } && !ReferenceEquals(target, _draggedTrack))
        {
            e.AcceptedOperation = DataPackageOperation.Move;
            e.DragUIOverride.Caption = Loc.Get("Playlist_DropHere");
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
        if (dragged is not null && sender is TrackRowControl { Item: { } target })
        {
            try
            {
                await ViewModel.MoveTrackToAsync(dragged, target);
            }
            catch (Exception ex)
            {
                ViewModel.ReportError(Loc.Get("Playlist_ReorderFailedTitle"), ex.Message);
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
                dialogTitle: Loc.Get("Playlist_Edit"),
                primaryButtonText: Loc.Get("Common_Save"),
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
            ViewModel.ReportError(Loc.Get("Playlist_EditFailedTitle"), ex.Message);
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
            Title = Loc.Get("Playlist_Delete"),
            Content = Loc.Format("Playlist_DeleteConfirmFormat", ViewModel.Title),
            PrimaryButtonText = Loc.Get("Common_Delete"),
            CloseButtonText = Loc.Get("Common_Cancel"),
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
            ViewModel.ReportError(Loc.Get("Playlist_DeleteFailedTitle"), ex.Message);
        }
    }
}
