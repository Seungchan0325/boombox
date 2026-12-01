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

    private const string GridCard = """
        { "musicTwoRowItemRenderer": {
            "title": { "runs": [ { "text": "Album" } ] },
            "navigationEndpoint": { "browseEndpoint": { "browseId": "MPREb_1",
              "browseEndpointContextSupportedConfigs": { "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ALBUM" } } } } } }
        """;

    private static BrowseFeedPage ParseSections(string sections) => BrowseFeedParser.Parse($$"""
        { "contents": { "singleColumnBrowseResultsRenderer": { "tabs": [ { "tabRenderer": { "content": {
          "sectionListRenderer": { "contents": [ {{sections}} ] } } } } ] } } }
        """);

    [Fact]
    public void Grid_ThatIsTheWholePageIsACardGridWithItsContinuation()
    {
        var page = ParseSections($$"""
            { "gridRenderer": { "items": [ {{GridCard}}, {{GridCard}} ],
              "continuations": [ { "nextContinuationData": { "continuation": "GRID_NEXT" } } ] } }
            """);

        var section = Assert.Single(page.Sections);
        Assert.Equal(BrowseSectionLayout.CardGrid, section.Layout);
        Assert.Empty(section.Title);
        Assert.Equal(2, section.Items.Count);
        Assert.Equal("GRID_NEXT", page.ContinuationToken);
    }

    [Fact]
    public void Grid_WithOtherSectionsStaysACarousel()
    {
        const string shelf = $$"""{ "musicCarouselShelfRenderer": { "contents": [ {{GridCard}} ] } }""";
        const string grid = $$"""{ "gridRenderer": { "items": [ {{GridCard}} ] } }""";

        foreach (var sections in new[] { $"{shelf}, {grid}", $"{grid}, {grid}", shelf })
        {
            Assert.All(ParseSections(sections).Sections, s => Assert.Equal(BrowseSectionLayout.Carousel, s.Layout));
        }
    }

    [Fact]
    public void Grid_BothKindsOfContinuationAreCardGrids()
    {
        var legacy = BrowseFeedParser.Parse($$"""
            { "continuationContents": { "gridContinuation": { "items": [ {{GridCard}} ] } } }
            """);
        Assert.Equal(BrowseSectionLayout.CardGrid, Assert.Single(legacy.Sections).Layout);

        var appended = BrowseFeedParser.Parse($$"""
            { "onResponseReceivedActions": [ { "appendContinuationItemsAction": { "continuationItems": [
              {{GridCard}},
              { "continuationItemRenderer": { "continuationEndpoint": { "continuationCommand": { "token": "NEXT" } } } } ] } } ] }
            """);
        Assert.Equal(BrowseSectionLayout.CardGrid, Assert.Single(appended.Sections).Layout);
        Assert.Equal("NEXT", appended.ContinuationToken);
    }
}
