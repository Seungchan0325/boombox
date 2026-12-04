using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.ViewModels;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Boombox.Views.Helpers;

/// <summary>
/// Builds consistent Fluent 2 right-click MenuFlyouts for track rows across all pages.
/// </summary>
public static class TrackContextMenuBuilder
{
    public static MenuFlyout Build(
        TrackItemViewModel item,
        XamlRoot? xamlRoot = null,
        Func<TrackItemViewModel, Task>? onRemoveFromPlaylist = null,
        Func<TrackItemViewModel, int, Task>? onMoveInPlaylist = null,
        Func<TrackItemViewModel, int, bool>? canMoveInPlaylist = null)
    {
        var services = App.CurrentApp.Services;
        var queue = services.GetRequiredService<IQueueService>();
        var writeClient = services.GetRequiredService<IInnerTubeWriteClient>();
        var shell = services.GetRequiredService<ShellViewModel>();

        var track = item.Track;
        var flyout = new MenuFlyout();

        var playNextItem = new MenuFlyoutItem
        {
            Text = Loc.Get("Queue_PlayNext"),
            Icon = new FontIcon { Glyph = "\uE893" }
        };
        // On an empty queue, enqueueing starts playback, which throws if the track can't be
        // opened. These handlers are async void, so an escaping exception would end the app.
        playNextItem.Click += async (_, _) =>
        {
            try
            {
                await queue.EnqueueNextAsync(track);
                shell.ShowBanner(InfoBarSeverity.Informational, Loc.Get("Queue_AddedTitle"), Loc.Format("Queue_TrackNextFormat", track.Title));
            }
            catch (Exception ex)
            {
                shell.ShowBanner(InfoBarSeverity.Error, Loc.Get("Playback_ErrorTitle"), ex.Message);
            }
        };
        flyout.Items.Add(playNextItem);

        var addQueueItem = new MenuFlyoutItem
        {
            Text = Loc.Get("Queue_AddLast"),
            Icon = new FontIcon { Glyph = "\uEA37" }
        };
        addQueueItem.Click += async (_, _) =>
        {
            try
            {
                await queue.EnqueueLastAsync(track);
                shell.ShowBanner(InfoBarSeverity.Informational, Loc.Get("Queue_AddedTitle"), Loc.Format("Queue_TrackLastFormat", track.Title));
            }
            catch (Exception ex)
            {
                shell.ShowBanner(InfoBarSeverity.Error, Loc.Get("Playback_ErrorTitle"), ex.Message);
            }
        };
        flyout.Items.Add(addQueueItem);

        var mixItem = new MenuFlyoutItem
        {
            Text = Loc.Get("Menu_StartMix"),
            Icon = new FontIcon { Glyph = "\uE93E" }
        };
        mixItem.Click += async (_, _) => await shell.PlayMixWithFeedbackAsync($"RDAMVM{track.VideoId}", track.VideoId);
        flyout.Items.Add(mixItem);

        var likeItem = new MenuFlyoutItem
        {
            Text = item.IsLiked ? Loc.Get("Player_Unlike") : Loc.Get("Player_AddLike"),
            Icon = new FontIcon { Glyph = item.IsLiked ? "\uEB52" : "\uEB51" }
        };
        likeItem.Click += async (_, _) => await ToggleLikeAsync(item);
        flyout.Items.Add(likeItem);

        var likeService = services.GetRequiredService<TrackLikeService>();
        var isDisliked = likeService.IsDisliked(track);
        var dislikeItem = new MenuFlyoutItem
        {
            Text = isDisliked ? Loc.Get("Player_RemoveDislike") : Loc.Get("Player_Dislike"),
            Icon = new FontIcon { Glyph = "\uE8E0" }
        };
        dislikeItem.Click += async (_, _) =>
        {
            var dislike = !isDisliked;
            try
            {
                await likeService.SetDislikedAsync(track.VideoId, dislike, item.IsLiked);
                if (dislike)
                {
                    shell.ShowBanner(InfoBarSeverity.Informational, Loc.Get("Player_DislikedTitle"), Loc.Format("Player_DislikedFormat", track.Title));
                    // As on YouTube Music, disliking the playing track skips it.
                    if (queue.CurrentTrack?.VideoId == track.VideoId)
                    {
                        await queue.NextAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                shell.ShowBanner(InfoBarSeverity.Error, Loc.Get("Player_DislikeFailed"), ex.Message);
            }
        };
        flyout.Items.Add(dislikeItem);

        // Song-level library save (separate from likes), when the row carries its tokens.
        if (track.IsInLibrary is { } inLibrary &&
            (inLibrary ? track.LibraryRemoveToken : track.LibraryAddToken) is { Length: > 0 } libraryToken)
        {
            var libraryItem = new MenuFlyoutItem
            {
                Text = inLibrary ? Loc.Get("Library_Remove") : Loc.Get("Library_Save"),
                Icon = new FontIcon { Glyph = inLibrary ? "\uE8D9" : "\uE8F4" }
            };
            libraryItem.Click += async (_, _) => await SendFeedbackAsync(
                writeClient,
                shell,
                libraryToken,
                inLibrary ? Loc.Get("Library_Removed") : Loc.Get("Library_Saved"),
                $"'{track.Title}'");
            flyout.Items.Add(libraryItem);
        }

        // Add to playlist submenu
        var addToPlaylistSub = new MenuFlyoutSubItem
        {
            Text = Loc.Get("Playlist_Add"),
            Icon = new FontIcon { Glyph = "\uE710" }
        };

        var newPlaylistItem = new MenuFlyoutItem
        {
            Text = Loc.Get("Playlist_New"),
            Icon = new FontIcon { Glyph = "\uE710" },
            IsEnabled = xamlRoot is not null
        };
        newPlaylistItem.Click += async (_, _) =>
        {
            if (xamlRoot is null)
            {
                return;
            }

            try
            {
                if (await ShowPlaylistDialogAsync(xamlRoot, Loc.Get("Playlist_New"), Loc.Get("Common_Create")) is { } created)
                {
                    await shell.CreatePlaylistAsync(created.Title, created.Description, created.Privacy, new[] { track.VideoId });
                }
            }
            catch (Exception ex)
            {
                shell.ShowBanner(InfoBarSeverity.Error, Loc.Get("Playlist_CreateFailedTitle"), ex.Message);
            }
        };
        addToPlaylistSub.Items.Add(newPlaylistItem);

        // Only your own playlists accept tracks; fall back to all of them if ownership is unknown.
        var targets = shell.UserPlaylists.Where(static p => p.IsOwned).ToList();
        if (targets.Count == 0)
        {
            targets = shell.UserPlaylists.ToList();
        }

        if (targets.Count > 0)
        {
            addToPlaylistSub.Items.Add(new MenuFlyoutSeparator());
        }

        foreach (var pl in targets)
        {
            var plItem = new MenuFlyoutItem { Text = pl.Title };
            plItem.Click += async (_, _) => await AddToPlaylistAsync(writeClient, shell, track, pl, xamlRoot);
            addToPlaylistSub.Items.Add(plItem);
        }

        flyout.Items.Add(addToPlaylistSub);
        OfflineActions.AddTrackItem(flyout, track);

        if (onMoveInPlaylist is not null && item.CanRemoveFromPlaylist)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());

            var moveUp = new MenuFlyoutItem
            {
                Text = Loc.Get("Playlist_MoveUp"),
                Icon = new FontIcon { Glyph = "\uE74A" },
                IsEnabled = canMoveInPlaylist?.Invoke(item, -1) ?? true
            };
            moveUp.Click += async (_, _) => await onMoveInPlaylist(item, -1);
            flyout.Items.Add(moveUp);

            var moveDown = new MenuFlyoutItem
            {
                Text = Loc.Get("Playlist_MoveDown"),
                Icon = new FontIcon { Glyph = "\uE74B" },
                IsEnabled = canMoveInPlaylist?.Invoke(item, 1) ?? true
            };
            moveDown.Click += async (_, _) => await onMoveInPlaylist(item, 1);
            flyout.Items.Add(moveDown);
        }

        if (onRemoveFromPlaylist is not null && item.CanRemoveFromPlaylist)
        {
            var removeItem = new MenuFlyoutItem
            {
                Text = Loc.Get("Playlist_RemoveTrack"),
                Icon = new FontIcon { Glyph = "\uE74D" }
            };
            removeItem.Click += async (_, _) => await onRemoveFromPlaylist(item);
            flyout.Items.Add(removeItem);
        }

        AddFeedbackActions(flyout, track.FeedbackActions, writeClient, shell);

        flyout.Items.Add(new MenuFlyoutSeparator());

        if (!string.IsNullOrWhiteSpace(track.Album?.BrowseId))
        {
            var goAlbum = new MenuFlyoutItem
            {
                Text = Loc.Get("Menu_GoToAlbum"),
                Icon = new FontIcon { Glyph = "\uE93C" }
            };
            goAlbum.Click += (_, _) => shell.OpenCollection(track.Album.BrowseId, track.Album.Title);
            flyout.Items.Add(goAlbum);
        }

        var firstArtist = track.Artists.FirstOrDefault(static a => !string.IsNullOrWhiteSpace(a.BrowseId));
        if (firstArtist is not null)
        {
            var goArtist = new MenuFlyoutItem
            {
                Text = Loc.Format("Menu_GoToArtistFormat", firstArtist.Name),
                Icon = new FontIcon { Glyph = "\uE77B" }
            };
            goArtist.Click += (_, _) => shell.OpenArtist(firstArtist.BrowseId!, firstArtist.Name);
            flyout.Items.Add(goArtist);
        }

        var copyLink = new MenuFlyoutItem
        {
            Text = Loc.Get("Common_CopyLink"),
            Icon = new FontIcon { Glyph = "\uE71B" }
        };
        copyLink.Click += (_, _) =>
        {
            LinkClipboard.Copy(LinkClipboard.TrackUrl(track.VideoId));
            shell.ShowBanner(InfoBarSeverity.Success, Loc.Get("Common_LinkCopied"), Loc.Format("Common_LinkCopiedFormat", track.Title));
        };
        flyout.Items.Add(copyLink);

        var openBrowser = new MenuFlyoutItem
        {
            Text = Loc.Get("Common_OpenInBrowser"),
            Icon = new FontIcon { Glyph = "\uE8A7" }
        };
        openBrowser.Click += async (_, _) => await MenuActions.RunGuardedAsync(async () =>
        {
            if (Uri.TryCreate(LinkClipboard.TrackUrl(track.VideoId), UriKind.Absolute, out var uri))
            {
                await Launcher.LaunchUriAsync(uri);
            }
        }, shell, openBrowser.Text);
        flyout.Items.Add(openBrowser);

        return flyout;
    }

    /// <summary>Server-labelled feedback entries (기록에서 삭제, 관심 없음, 다시 듣기에 고정...).</summary>
    public static void AddFeedbackActions(
        MenuFlyout flyout,
        IReadOnlyList<MenuFeedbackAction> actions,
        IInnerTubeWriteClient writeClient,
        ShellViewModel shell)
    {
        if (actions.Count == 0)
        {
            return;
        }

        flyout.Items.Add(new MenuFlyoutSeparator());
        foreach (var action in actions)
        {
            var item = new MenuFlyoutItem
            {
                Text = action.Text,
                Icon = new FontIcon { Glyph = FeedbackGlyph(action.IconType) }
            };
            item.Click += async (_, _) =>
            {
                if (await SendFeedbackAsync(writeClient, shell, action.FeedbackToken, action.Text, Loc.Get("Common_RequestProcessed")) &&
                    IsHistoryRemoval(action.IconType))
                {
                    WeakReferenceMessenger.Default.Send(new HistoryEntryRemovedMessage(action.FeedbackToken));
                }
            };
            flyout.Items.Add(item);
        }
    }

    private static bool IsHistoryRemoval(string? iconType) => iconType is "REMOVE_FROM_HISTORY" or "DELETE";

    private static string FeedbackGlyph(string? iconType) => iconType switch
    {
        _ when IsHistoryRemoval(iconType) => "\uE74D",
        "KEEP" or "PIN" => "\uE718",
        "DISMISS_QUEUE" or "NOT_INTERESTED" or "DISLIKE" => "\uE8E0",
        _ => "\uE7E7"
    };

    private static async Task<bool> SendFeedbackAsync(
        IInnerTubeWriteClient writeClient,
        ShellViewModel shell,
        string token,
        string title,
        string message)
    {
        try
        {
            if (await writeClient.SendFeedbackAsync(new[] { token }))
            {
                shell.ShowBanner(InfoBarSeverity.Success, title, message);
                return true;
            }

            shell.ShowBanner(InfoBarSeverity.Warning, title, Loc.Get("Common_RequestNotProcessed"));
        }
        catch (Exception ex)
        {
            shell.ShowBanner(InfoBarSeverity.Error, title, ex.Message);
        }

        return false;
    }

    /// <summary>
    /// Adds a track to a playlist; when it is already there, asks before adding it again.
    /// </summary>
    private static async Task AddToPlaylistAsync(
        IInnerTubeWriteClient writeClient,
        ShellViewModel shell,
        Track track,
        PlaylistSummary pl,
        XamlRoot? xamlRoot)
    {
        try
        {
            var res = await writeClient.AddTrackToPlaylistAsync(pl.PlaylistId, track.VideoId);
            if (!res.Succeeded && xamlRoot is not null)
            {
                var confirm = new ContentDialog
                {
                    Title = Loc.Get("Playlist_DuplicateTitle"),
                    Content = Loc.Format("Playlist_DuplicateFormat", track.Title, pl.Title),
                    PrimaryButtonText = Loc.Get("Common_Add"),
                    CloseButtonText = Loc.Get("Common_Cancel"),
                    DefaultButton = ContentDialogButton.Close
                };

                if (await DialogHost.ShowAsync(confirm, xamlRoot) != ContentDialogResult.Primary)
                {
                    return;
                }

                res = await writeClient.AddTrackToPlaylistAsync(pl.PlaylistId, track.VideoId, allowDuplicate: true);
            }

            if (res.Succeeded)
            {
                shell.ShowBanner(InfoBarSeverity.Success, Loc.Get("Playlist_AddedTitle"), Loc.Format("Playlist_AddedToFormat", track.Title, pl.Title));
            }
            else
            {
                shell.ShowBanner(InfoBarSeverity.Warning, Loc.Get("Playlist_NotAddedTitle"), Loc.Format("Playlist_NotAddedToFormat", pl.Title));
            }
        }
        catch (Exception ex)
        {
            shell.ShowBanner(InfoBarSeverity.Error, Loc.Get("Playlist_AddFailedTitle"), ex.Message);
        }
    }

    /// <summary>
    /// Optimistically flips the track's like state, syncs the queue, and rolls back on failure.
    /// </summary>
    public static async Task ToggleLikeAsync(TrackItemViewModel item)
    {
        var services = App.CurrentApp.Services;
        try
        {
            await services.GetRequiredService<TrackLikeService>().SetLikedAsync(item.Track.VideoId, !item.IsLiked);
        }
        catch (Exception ex)
        {
            services.GetRequiredService<ShellViewModel>().ShowBanner(InfoBarSeverity.Error, Loc.Get("Player_LikeFailed"), ex.Message);
        }
    }

    public static async Task<(string Title, string Description, string Privacy)?> ShowPlaylistDialogAsync(
        XamlRoot xamlRoot,
        string dialogTitle,
        string primaryButtonText,
        string initialTitle = "",
        string initialDescription = "",
        string? initialPrivacy = null)
    {
        var titleBox = new TextBox
        {
            Header = Loc.Get("Common_Title"),
            PlaceholderText = Loc.Get("Playlist_NamePlaceholder"),
            Text = initialTitle
        };
        var descBox = new TextBox
        {
            Header = Loc.Get("Playlist_DescriptionHeader"),
            PlaceholderText = Loc.Get("Playlist_DescriptionPlaceholder"),
            Text = initialDescription,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 76
        };
        var privacyCombo = new ComboBox
        {
            Header = Loc.Get("Playlist_PrivacyHeader"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { Loc.Get("Playlist_PrivacyPrivate"), Loc.Get("Playlist_PrivacyUnlisted"), Loc.Get("Playlist_PrivacyPublic") },
            SelectedIndex = initialPrivacy switch
            {
                "UNLISTED" => 1,
                "PUBLIC" => 2,
                _ => 0
            }
        };

        var panel = new StackPanel { Spacing = 12, MinWidth = 340 };
        panel.Children.Add(titleBox);
        panel.Children.Add(descBox);
        panel.Children.Add(privacyCombo);

        var dialog = new ContentDialog
        {
            Title = dialogTitle,
            Content = panel,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = Loc.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(initialTitle)
        };
        titleBox.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(titleBox.Text);

        // Enter presses the default button; keep the dialog open if the title is empty.
        dialog.PrimaryButtonClick += (_, args) => args.Cancel = string.IsNullOrWhiteSpace(titleBox.Text);

        var result = await DialogHost.ShowAsync(dialog, xamlRoot);
        if (result != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(titleBox.Text))
        {
            return null;
        }

        var privacy = privacyCombo.SelectedIndex switch
        {
            1 => "UNLISTED",
            2 => "PUBLIC",
            _ => "PRIVATE"
        };

        return (titleBox.Text.Trim(), descBox.Text.Trim(), privacy);
    }
}
