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
        Func<TrackItemViewModel, int, Task>? onMoveInPlaylist = null)
    {
        var services = App.CurrentApp.Services;
        var queue = services.GetRequiredService<IQueueService>();
        var writeClient = services.GetRequiredService<IInnerTubeWriteClient>();
        var shell = services.GetRequiredService<ShellViewModel>();

        var track = item.Track;
        var flyout = new MenuFlyout();

        var playNextItem = new MenuFlyoutItem
        {
            Text = "다음에 재생",
            Icon = new FontIcon { Glyph = "\uE893" }
        };
        // On an empty queue, enqueueing starts playback, which throws if the track can't be
        // opened. These handlers are async void, so an escaping exception would end the app.
        playNextItem.Click += async (_, _) =>
        {
            try
            {
                await queue.EnqueueNextAsync(track);
                shell.ShowBanner(InfoBarSeverity.Informational, "대기열 추가", $"'{track.Title}' 곡을 다음에 재생합니다.");
            }
            catch (Exception ex)
            {
                shell.ShowBanner(InfoBarSeverity.Error, "재생 오류", ex.Message);
            }
        };
        flyout.Items.Add(playNextItem);

        var addQueueItem = new MenuFlyoutItem
        {
            Text = "대기열에 추가",
            Icon = new FontIcon { Glyph = "\uEA37" }
        };
        addQueueItem.Click += async (_, _) =>
        {
            try
            {
                await queue.EnqueueLastAsync(track);
                shell.ShowBanner(InfoBarSeverity.Informational, "대기열 추가", $"'{track.Title}' 곡을 대기열 끝에 추가했습니다.");
            }
            catch (Exception ex)
            {
                shell.ShowBanner(InfoBarSeverity.Error, "재생 오류", ex.Message);
            }
        };
        flyout.Items.Add(addQueueItem);

        var mixItem = new MenuFlyoutItem
        {
            Text = "믹스 시작",
            Icon = new FontIcon { Glyph = "\uE93E" }
        };
        mixItem.Click += async (_, _) => await shell.PlayMixWithFeedbackAsync($"RDAMVM{track.VideoId}", track.VideoId);
        flyout.Items.Add(mixItem);

        var likeItem = new MenuFlyoutItem
        {
            Text = item.IsLiked ? "좋아요 취소" : "좋아요 표시",
            Icon = new FontIcon { Glyph = item.IsLiked ? "\uEB52" : "\uEB51" }
        };
        likeItem.Click += async (_, _) => await ToggleLikeAsync(item);
        flyout.Items.Add(likeItem);

        var likeService = services.GetRequiredService<TrackLikeService>();
        var isDisliked = likeService.IsDisliked(track);
        var dislikeItem = new MenuFlyoutItem
        {
            Text = isDisliked ? "싫어요 취소" : "싫어요 표시",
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
                    shell.ShowBanner(InfoBarSeverity.Informational, "싫어요 표시", $"'{track.Title}' 곡과 비슷한 곡을 덜 추천합니다.");
                    // As on YouTube Music, disliking the playing track skips it.
                    if (queue.CurrentTrack?.VideoId == track.VideoId)
                    {
                        await queue.NextAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                shell.ShowBanner(InfoBarSeverity.Error, "싫어요 변경 실패", ex.Message);
            }
        };
        flyout.Items.Add(dislikeItem);

        // Song-level library save (separate from likes), when the row carries its tokens.
        if (track.IsInLibrary is { } inLibrary &&
            (inLibrary ? track.LibraryRemoveToken : track.LibraryAddToken) is { Length: > 0 } libraryToken)
        {
            var libraryItem = new MenuFlyoutItem
            {
                Text = inLibrary ? "보관함에서 삭제" : "보관함에 저장",
                Icon = new FontIcon { Glyph = inLibrary ? "\uE8D9" : "\uE8F4" }
            };
            libraryItem.Click += async (_, _) => await SendFeedbackAsync(
                writeClient,
                shell,
                libraryToken,
                inLibrary ? "보관함에서 삭제됨" : "보관함에 저장됨",
                $"'{track.Title}'");
            flyout.Items.Add(libraryItem);
        }

        // Add to playlist submenu
        var addToPlaylistSub = new MenuFlyoutSubItem
        {
            Text = "재생목록에 추가",
            Icon = new FontIcon { Glyph = "\uE710" }
        };

        var newPlaylistItem = new MenuFlyoutItem
        {
            Text = "새 재생목록",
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
                if (await ShowPlaylistDialogAsync(xamlRoot, "새 재생목록", "만들기") is { } created)
                {
                    await shell.CreatePlaylistAsync(created.Title, created.Description, created.Privacy, new[] { track.VideoId });
                }
            }
            catch (Exception ex)
            {
                shell.ShowBanner(InfoBarSeverity.Error, "재생목록 생성 실패", ex.Message);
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
                Text = "위로 이동",
                Icon = new FontIcon { Glyph = "\uE74A" }
            };
            moveUp.Click += async (_, _) => await onMoveInPlaylist(item, -1);
            flyout.Items.Add(moveUp);

            var moveDown = new MenuFlyoutItem
            {
                Text = "아래로 이동",
                Icon = new FontIcon { Glyph = "\uE74B" }
            };
            moveDown.Click += async (_, _) => await onMoveInPlaylist(item, 1);
            flyout.Items.Add(moveDown);
        }

        if (onRemoveFromPlaylist is not null && item.CanRemoveFromPlaylist)
        {
            var removeItem = new MenuFlyoutItem
            {
                Text = "이 재생목록에서 제거",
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
                Text = "앨범으로 이동",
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
                Text = $"아티스트로 이동 ({firstArtist.Name})",
                Icon = new FontIcon { Glyph = "\uE77B" }
            };
            goArtist.Click += (_, _) => shell.OpenArtist(firstArtist.BrowseId!, firstArtist.Name);
            flyout.Items.Add(goArtist);
        }

        var copyLink = new MenuFlyoutItem
        {
            Text = "링크 복사",
            Icon = new FontIcon { Glyph = "\uE71B" }
        };
        copyLink.Click += (_, _) =>
        {
            LinkClipboard.Copy(LinkClipboard.TrackUrl(track.VideoId));
            shell.ShowBanner(InfoBarSeverity.Success, "링크 복사됨", $"'{track.Title}' 링크를 클립보드에 복사했습니다.");
        };
        flyout.Items.Add(copyLink);

        var openBrowser = new MenuFlyoutItem
        {
            Text = "브라우저에서 YouTube Music 열기",
            Icon = new FontIcon { Glyph = "\uE8A7" }
        };
        openBrowser.Click += async (_, _) =>
        {
            if (Uri.TryCreate($"https://music.youtube.com/watch?v={track.VideoId}", UriKind.Absolute, out var uri))
            {
                await Launcher.LaunchUriAsync(uri);
            }
        };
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
                if (await SendFeedbackAsync(writeClient, shell, action.FeedbackToken, action.Text, "요청을 반영했습니다.") &&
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

            shell.ShowBanner(InfoBarSeverity.Warning, title, "서버가 요청을 처리하지 않았습니다.");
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
                    Title = "이미 추가된 곡",
                    Content = $"'{track.Title}' 곡이 이미 '{pl.Title}'에 있습니다. 그래도 추가할까요?",
                    PrimaryButtonText = "추가",
                    CloseButtonText = "취소",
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
                shell.ShowBanner(InfoBarSeverity.Success, "재생목록에 추가됨", $"'{track.Title}' 곡을 '{pl.Title}'에 추가했습니다.");
            }
            else
            {
                shell.ShowBanner(InfoBarSeverity.Warning, "추가하지 못함", $"'{pl.Title}'에 곡을 추가할 수 없습니다.");
            }
        }
        catch (Exception ex)
        {
            shell.ShowBanner(InfoBarSeverity.Error, "재생목록 추가 실패", ex.Message);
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
            services.GetRequiredService<ShellViewModel>().ShowBanner(InfoBarSeverity.Error, "좋아요 변경 실패", ex.Message);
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
            Header = "제목",
            PlaceholderText = "재생목록 이름 입력",
            Text = initialTitle
        };
        var descBox = new TextBox
        {
            Header = "설명 (선택)",
            PlaceholderText = "재생목록 설명 입력",
            Text = initialDescription,
            AcceptsReturn = true,
            Height = 76
        };
        var privacyCombo = new ComboBox
        {
            Header = "공개 범위",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "비공개 (PRIVATE)", "일부 공개 (UNLISTED)", "공개 (PUBLIC)" },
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
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary
        };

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
