using System.Text.Json;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsers;
using Xunit;

namespace Boombox.Tests;

public sealed class MusicVideoCardTests
{
    private static BrowseItem? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return RendererParsers.ParseTwoRowItem(doc.RootElement.Clone());
    }

    [Fact]
    public void ParseTwoRowItem_FlagsSixteenByNineAspectAsVideo()
    {
        var item = Parse("""
        {
          "title": { "runs": [ { "text": "Love wins all" } ] },
          "subtitle": { "runs": [ { "text": "아이유" } ] },
          "aspectRatio": "MUSIC_TWO_ROW_ITEM_THUMBNAIL_ASPECT_RATIO_RECTANGLE_16_9",
          "thumbnailRenderer": { "musicThumbnailRenderer": { "thumbnail": { "thumbnails": [
            { "url": "https://lh3.googleusercontent.com/abc=w400-h225-l90-rj", "width": 400, "height": 225 } ] } } },
          "navigationEndpoint": { "watchEndpoint": { "videoId": "mvVideo1" } }
        }
        """);

        Assert.NotNull(item);
        Assert.True(item!.IsVideo);
        Assert.Equal("mvVideo1", item.Track?.VideoId);
        Assert.EndsWith("=w544-h306-l90-rj", item.ThumbnailUrl);
    }

    [Fact]
    public void ParseTwoRowItem_UsesMusicVideoTypeAndThumbnailShapeFallbacks()
    {
        var omv = Parse("""
        {
          "title": { "runs": [ { "text": "MV" } ] },
          "navigationEndpoint": { "watchEndpoint": { "videoId": "v1",
            "watchEndpointMusicSupportedConfigs": { "watchEndpointMusicConfig": { "musicVideoType": "MUSIC_VIDEO_TYPE_OMV" } } } }
        }
        """);
        var atv = Parse("""
        {
          "title": { "runs": [ { "text": "Song" } ] },
          "navigationEndpoint": { "watchEndpoint": { "videoId": "v2",
            "watchEndpointMusicSupportedConfigs": { "watchEndpointMusicConfig": { "musicVideoType": "MUSIC_VIDEO_TYPE_ATV" } } } }
        }
        """);
        var wideThumbPlaylist = Parse("""
        {
          "title": { "runs": [ { "text": "Video mix" } ] },
          "thumbnailRenderer": { "musicThumbnailRenderer": { "thumbnail": { "thumbnails": [
            { "url": "https://i.ytimg.com/vi/x/hq720.jpg", "width": 480, "height": 270 } ] } } },
          "navigationEndpoint": { "browseEndpoint": { "browseId": "VLPLxyz" } }
        }
        """);

        Assert.True(omv!.IsVideo);
        Assert.False(atv!.IsVideo);
        Assert.True(wideThumbPlaylist!.IsVideo);
        Assert.Equal("https://i.ytimg.com/vi/x/hq720.jpg", wideThumbPlaylist.ThumbnailUrl);
    }
}
