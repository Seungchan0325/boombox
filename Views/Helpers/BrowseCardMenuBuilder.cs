using Boombox.Core;
using Boombox.Core.Models;
using Boombox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Boombox.Views.Helpers;

/// <summary>
/// Builds the ⋮ / right-click menu for a browse card. Track cards get the full track menu;
/// albums, playlists and artists get open + open-in-browser actions.
/// </summary>
public static class BrowseCardMenuBuilder
{
    public static MenuFlyout? Build(BrowseCardViewModel card, XamlRoot? xamlRoot)
    {
        if (card.Track is { } track)
        {
            return TrackContextMenuBuilder.Build(new TrackItemViewModel(track), xamlRoot);
        }

        if (!card.HasContextMenu)
        {
            return null;
        }

        var shell = App.CurrentApp.Services.GetRequiredService<ShellViewModel>();
        var flyout = new MenuFlyout();

        var (openText, openGlyph) = card.Kind switch
        {
            BrowseItemKind.Artist => (Loc.Get("Menu_OpenArtist"), ""),
            BrowseItemKind.Album => (Loc.Get("Menu_OpenAlbum"), ""),
            BrowseItemKind.Playlist => (Loc.Get("Menu_OpenPlaylist"), ""),
            BrowseItemKind.Mix => (Loc.Get("Menu_PlayMix"), ""),
            _ => (Loc.Get("Common_Open"), "")
        };
        var openItem = new MenuFlyoutItem { Text = openText, Icon = new FontIcon { Glyph = openGlyph } };
        openItem.Click += (_, _) => shell.OpenBrowseItem(card.Item);
        flyout.Items.Add(openItem);

        if (card.IsCollection)
        {
            AddCollectionPlayItems(flyout, card, shell, xamlRoot);
        }

        TrackContextMenuBuilder.AddFeedbackActions(
            flyout,
            card.Item.FeedbackActions,
            App.CurrentApp.Services.GetRequiredService<Boombox.Core.Abstractions.IInnerTubeWriteClient>(),
            shell);

        if (BuildWebUri(card) is { } uri)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var openBrowser = new MenuFlyoutItem
            {
                Text = Loc.Get("Common_OpenInBrowser"),
                Icon = new FontIcon { Glyph = "" }
            };
            openBrowser.Click += async (_, _) => await MenuActions.RunGuardedAsync(
                async () => await Launcher.LaunchUriAsync(uri), shell, openBrowser.Text);
            flyout.Items.Add(openBrowser);

            var copyLink = new MenuFlyoutItem { Text = Loc.Get("Common_CopyLink"), Icon = new FontIcon { Glyph = "\uE71B" } };
            copyLink.Click += (_, _) =>
            {
                LinkClipboard.Copy(uri.AbsoluteUri);
                shell.ShowBanner(InfoBarSeverity.Success, Loc.Get("Common_LinkCopied"), Loc.Format("Common_LinkCopiedFormat", card.Title));
            };
            flyout.Items.Add(copyLink);
        }

        return flyout;
    }

    /// <summary>Play / shuffle / mix / queue / add-to-playlist entries for album and playlist cards.</summary>
    private static void AddCollectionPlayItems(MenuFlyout flyout, BrowseCardViewModel card, ShellViewModel shell, XamlRoot? xamlRoot)
    {
        var item = card.Item;
        flyout.Items.Add(new MenuFlyoutSeparator());

        void Add(string text, string glyph, Func<Task> action)
        {
            var menuItem = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            menuItem.Click += async (_, _) => await MenuActions.RunGuardedAsync(action, shell, text);
            flyout.Items.Add(menuItem);
        }

        Add(Loc.Get("Menu_PlayNow"), "\uE768", () => shell.PlayCollectionAsync(item));
        Add(Loc.Get("Common_ShufflePlay"), "\uE8B1", () => shell.PlayCollectionAsync(item, shuffle: true));
        Add(Loc.Get("Menu_StartRadio"), "\uE93E", () => shell.StartCollectionMixAsync(item));
        Add(Loc.Get("Queue_PlayNext"), "\uE893", () => shell.EnqueueCollectionAsync(item, playNext: true));
        Add(Loc.Get("Queue_AddLast"), "\uEA37", () => shell.EnqueueCollectionAsync(item, playNext: false));
        OfflineActions.AddCollectionItem(flyout, item.BrowseId ?? item.PlaylistId, item.Title, xamlRoot);

        flyout.Items.Add(new MenuFlyoutSeparator());
        if (item.IsOwned)
        {
            // Your own playlist: edit on its page, or delete it after confirming.
            Add(Loc.Get("Playlist_Edit"), "\uE70F", () =>
            {
                shell.OpenBrowseItem(item);
                return Task.CompletedTask;
            });
            Add(Loc.Get("Playlist_Delete"), "\uE74D", async () =>
            {
                if (xamlRoot is null)
                {
                    return;
                }

                var confirm = new ContentDialog
                {
                    Title = Loc.Get("Playlist_Delete"),
                    Content = Loc.Format("Playlist_DeleteConfirmFormat", item.Title),
                    PrimaryButtonText = Loc.Get("Common_Delete"),
                    CloseButtonText = Loc.Get("Common_Cancel"),
                    DefaultButton = ContentDialogButton.Close
                };

                if (await DialogHost.ShowAsync(confirm, xamlRoot) == ContentDialogResult.Primary)
                {
                    await shell.DeleteOwnedPlaylistAsync(item);
                }
            });
        }
        else
        {
            // Only the action that applies. Album cards carry no saved state (and albums aren't in the
            // library playlist list), so both stay there; choosing the one that doesn't apply only
            // says it's already saved / not in the library (the state is read before any change).
            var inLibrary = shell.IsInLibrary(item);
            if (inLibrary != true)
            {
                Add(Loc.Get("Library_Save"), "\uE8F4", () => shell.SetCollectionSavedAsync(item, save: true));
            }

            if (inLibrary != false)
            {
                Add(Loc.Get("Library_Remove"), "\uE8D9", () => shell.SetCollectionSavedAsync(item, save: false));
            }
        }
    }

    private static Uri? BuildWebUri(BrowseCardViewModel card)
    {
        string? url = card.Kind switch
        {
            BrowseItemKind.Mix when !string.IsNullOrWhiteSpace(card.PlaylistId) =>
                $"https://music.youtube.com/watch?list={Uri.EscapeDataString(card.PlaylistId)}",
            BrowseItemKind.Artist when !string.IsNullOrWhiteSpace(card.BrowseId) =>
                $"https://music.youtube.com/channel/{Uri.EscapeDataString(card.BrowseId)}",
            BrowseItemKind.Album or BrowseItemKind.Playlist when !string.IsNullOrWhiteSpace(card.PlaylistId) =>
                $"https://music.youtube.com/playlist?list={Uri.EscapeDataString(card.PlaylistId)}",
            BrowseItemKind.Album or BrowseItemKind.Playlist when !string.IsNullOrWhiteSpace(card.BrowseId) =>
                $"https://music.youtube.com/browse/{Uri.EscapeDataString(card.BrowseId)}",
            _ => null
        };

        return url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;
    }
}
