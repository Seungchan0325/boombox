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
            BrowseItemKind.Artist => ("아티스트 페이지 열기", ""),
            BrowseItemKind.Album => ("앨범 열기", ""),
            BrowseItemKind.Playlist => ("재생목록 열기", ""),
            BrowseItemKind.Mix => ("믹스 재생", ""),
            _ => ("열기", "")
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
                Text = "브라우저에서 YouTube Music 열기",
                Icon = new FontIcon { Glyph = "" }
            };
            openBrowser.Click += async (_, _) => await Launcher.LaunchUriAsync(uri);
            flyout.Items.Add(openBrowser);

            var copyLink = new MenuFlyoutItem { Text = "링크 복사", Icon = new FontIcon { Glyph = "\uE71B" } };
            copyLink.Click += (_, _) =>
            {
                LinkClipboard.Copy(uri.AbsoluteUri);
                shell.ShowBanner(InfoBarSeverity.Success, "링크 복사됨", $"'{card.Title}' 링크를 클립보드에 복사했습니다.");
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
            menuItem.Click += async (_, _) => await action();
            flyout.Items.Add(menuItem);
        }

        Add("바로 재생", "\uE768", () => shell.PlayCollectionAsync(item));
        Add("셔플 재생", "\uE8B1", () => shell.PlayCollectionAsync(item, shuffle: true));
        Add("믹스(라디오) 시작", "\uE93E", () => shell.StartCollectionMixAsync(item));
        Add("다음에 재생", "\uE893", () => shell.EnqueueCollectionAsync(item, playNext: true));
        Add("대기열에 추가", "\uEA37", () => shell.EnqueueCollectionAsync(item, playNext: false));
        OfflineActions.AddCollectionItem(flyout, item.BrowseId ?? item.PlaylistId, item.Title, xamlRoot);

        flyout.Items.Add(new MenuFlyoutSeparator());
        if (item.IsOwned)
        {
            // Your own playlist: edit on its page, or delete it after confirming.
            Add("재생목록 편집", "\uE70F", () =>
            {
                shell.OpenBrowseItem(item);
                return Task.CompletedTask;
            });
            Add("재생목록 삭제", "\uE74D", async () =>
            {
                if (xamlRoot is null)
                {
                    return;
                }

                var confirm = new ContentDialog
                {
                    Title = "재생목록 삭제",
                    Content = $"'{item.Title}' 재생목록을 영구적으로 삭제하시겠습니까?",
                    PrimaryButtonText = "삭제",
                    CloseButtonText = "취소",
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
            Add("보관함에 저장", "\uE8F4", () => shell.SetCollectionSavedAsync(item, save: true));
            Add("보관함에서 삭제", "\uE8D9", () => shell.SetCollectionSavedAsync(item, save: false));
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
