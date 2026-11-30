using System.Text.Json;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsers;
using Xunit;

namespace Boombox.Tests;

public sealed class ParserRegressionTests
{
    private static JsonElement MenuWithToggle(string defaultIcon, bool? isToggled)
    {
        var toggledJson = isToggled is null ? string.Empty : $", \"isToggled\": {(isToggled.Value ? "true" : "false")}";
        var json = $$"""
        {
          "menu": {
            "menuRenderer": {
              "items": [
                {
                  "toggleMenuServiceItemRenderer": {
                    "defaultIcon": { "iconType": "{{defaultIcon}}" }{{toggledJson}}
                  }
                }
              ]
            }
          }
        }
        """;
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    [Theory]
    [InlineData("UNFAVORITE", null, true)]
    [InlineData("UNFAVORITE", false, true)]
    [InlineData("UNFAVORITE", true, false)]
    [InlineData("FAVORITE", false, false)]
    [InlineData("FAVORITE", true, true)]
    [InlineData("LIKE", true, true)]
    public void ExtractIsLiked_ReadsToggleRelativeToTheDefaultIcon(string icon, bool? isToggled, bool expected)
    {
        Assert.Equal(expected, RendererParsers.ExtractIsLiked(MenuWithToggle(icon, isToggled)));
    }

    [Fact]
    public void ExtractIsLiked_FavoriteWithoutToggleStateIsUnknown()
    {
        Assert.Null(RendererParsers.ExtractIsLiked(MenuWithToggle("FAVORITE", null)));
    }

    private static JsonElement PlayableRow(string rowLink) => JsonDocument.Parse($$"""
        {
          {{rowLink}}
          "overlay": { "musicItemThumbnailOverlayRenderer": { "content": { "musicPlayButtonRenderer": {
            "playNavigationEndpoint": { "watchEndpoint": { "videoId": "firstSong01", "playlistId": "OLAK5uy_1" } } } } } },
          "flexColumns": [
            { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Title" } ] } } },
            { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [
              { "text": "Artist", "navigationEndpoint": { "browseEndpoint": { "browseId": "UCartist" } } },
              { "text": " • " },
              { "text": "Album", "navigationEndpoint": { "browseEndpoint": { "browseId": "MPREb_album" } } } ] } } }
          ]
        }
        """).RootElement.Clone();

    [Theory]
    [InlineData("MPREb_album", BrowseItemKind.Album)]
    [InlineData("UCartist", BrowseItemKind.Artist)]
    [InlineData("VLPLplaylist", BrowseItemKind.Playlist)]
    public void ResponsiveRow_ThatOpensAPageIsNotASongEvenWithAPlayButton(string browseId, BrowseItemKind expected)
    {
        var row = PlayableRow($"\"navigationEndpoint\": {{ \"browseEndpoint\": {{ \"browseId\": \"{browseId}\" }} }},");

        var item = RendererParsers.ParseResponsiveBrowseItem(row)!;

        Assert.Equal(expected, item.Kind);
        Assert.Equal(browseId, item.BrowseId);
        Assert.Null(item.Track);
        Assert.Contains(item.SubtitleRuns!, r => r.Text == "Artist" && r.TargetBrowseId == "UCartist");
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"navigationEndpoint\": { \"browseEndpoint\": { \"browseId\": \"MPEDepisode\" } },")]
    public void ResponsiveRow_SongsAndEpisodesStayPlayable(string rowLink)
    {
        var item = RendererParsers.ParseResponsiveBrowseItem(PlayableRow(rowLink))!;

        Assert.Equal(BrowseItemKind.Track, item.Kind);
        Assert.Equal("firstSong01", item.Track!.VideoId);
    }
}
