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
        }

        return flyout;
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
