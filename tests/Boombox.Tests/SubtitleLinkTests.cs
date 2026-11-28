using System.Text.Json;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsers;
using Xunit;

namespace Boombox.Tests;

public sealed class SubtitleLinkTests
{
    private static BrowseItem? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return RendererParsers.ParseTwoRowItem(doc.RootElement.Clone());
    }

    [Fact]
    public void ParseTwoRowItem_KeepsArtistLinkInAlbumSubtitle()
    {
        var item = Parse("""
        {
          "title": { "runs": [ { "text": "KEUNG(쿵)" } ] },
          "subtitle": { "runs": [
            { "text": "앨범" },
            { "text": " • " },
            { "text": "C JAMM", "navigationEndpoint": { "browseEndpoint": {
                "browseId": "UCartist123",
                "browseEndpointContextSupportedConfigs": { "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ARTIST" } } } } }
          ] },
          "navigationEndpoint": { "browseEndpoint": {
            "browseId": "MPREb_album1",
            "browseEndpointContextSupportedConfigs": { "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ALBUM" } } } }
        }
        """);

        Assert.NotNull(item);
        Assert.Equal("앨범 • C JAMM", item!.Subtitle);
        var runs = Assert.IsAssignableFrom<IReadOnlyList<TextLink>>(item.SubtitleRuns);
        Assert.Equal(3, runs.Count);
        Assert.False(runs[0].IsLink);
        Assert.False(runs[1].IsLink);
        Assert.True(runs[2].IsLink);
        Assert.Equal("C JAMM", runs[2].Text);
        Assert.Equal(BrowseItemKind.Artist, runs[2].TargetKind);
        Assert.Equal("UCartist123", runs[2].TargetBrowseId);
    }

    [Fact]
    public void ParseTwoRowItem_TrackCardLinksArtistAndAlbum()
    {
        var item = Parse("""
        {
          "title": { "runs": [ { "text": "In You Dream" } ] },
          "subtitle": { "runs": [
            { "text": "노래" },
            { "text": " • " },
            { "text": "카이", "navigationEndpoint": { "browseEndpoint": { "browseId": "UCkai" } } },
            { "text": " • " },
            { "text": "프랑켄슈타인", "navigationEndpoint": { "browseEndpoint": { "browseId": "MPREb_frank" } } }
          ] },
          "navigationEndpoint": { "watchEndpoint": { "videoId": "vid1" } }
        }
        """);

        Assert.NotNull(item);
        var links = item!.SubtitleRuns!.Where(static r => r.IsLink).ToList();
        Assert.Equal(2, links.Count);
        Assert.Equal((BrowseItemKind?)BrowseItemKind.Artist, links[0].TargetKind);
        Assert.Equal((BrowseItemKind?)BrowseItemKind.Album, links[1].TargetKind);
    }

    [Fact]
    public void ParseTwoRowItem_PlainSubtitleHasNoLinks()
    {
        var item = Parse("""
        {
          "title": { "runs": [ { "text": "밍기뉴" } ] },
          "subtitle": { "runs": [ { "text": "구독자 9만명" } ] },
          "navigationEndpoint": { "browseEndpoint": { "browseId": "UCmingginyu" } }
        }
        """);

        Assert.NotNull(item);
        var run = Assert.Single(item!.SubtitleRuns!);
        Assert.False(run.IsLink);
        Assert.Equal("구독자 9만명", run.Text);
    }
}
