using Boombox.InnerTube.Parsers;
using Boombox.InnerTube.Parsing;
using Xunit;

namespace Boombox.Tests;

/// <summary>
/// Shapes taken from live WEB_REMIX responses (docs/ytm-feature-and-api-gaps.md), trimmed to the
/// fields the parsers read.
/// </summary>
public sealed class YtmSchemaTests
{
    [Fact]
    public void ArtistDetail_ReadsCurrentImmersiveHeaderShape()
    {
        const string json = """
        {
          "header": {
            "musicImmersiveHeaderRenderer": {
              "title": { "runs": [ { "text": "아이유" } ] },
              "monthlyListenerCount": { "runs": [ { "text": "월간 시청자 2570만명" } ] },
              "subscriptionButton": {
                "subscribeButtonRenderer": {
                  "subscriberCountText": { "runs": [ { "text": "1040만" } ] },
                  "subscribed": false,
                  "channelId": "UC3SyT4_WLHzN7JmHQwKQZww",
                  "serviceEndpoints": [
                    { "subscribeEndpoint": { "channelIds": [ "UC3SyT4_WLHzN7JmHQwKQZww" ], "params": "EgIIGxgA" } }
                  ]
                }
              },
              "playButton": {
                "buttonRenderer": {
                  "navigationEndpoint": {
                    "watchEndpoint": { "videoId": "SvKQito06rk", "playlistId": "RDAOshuffle", "params": "wAEB8gECGAE%3D" }
                  }
                }
              },
              "startRadioButton": {
                "buttonRenderer": {
                  "navigationEndpoint": {
                    "watchPlaylistEndpoint": { "playlistId": "RDEMradio", "params": "wAEB" }
                  }
                }
              }
            }
          }
        }
        """;

        var detail = LibraryAndDetailParsers.ParseArtistDetail(json, "UCTUR0sVEkD8T5MlSHqgaI_Q");

        Assert.Equal("아이유", detail.Name);
        Assert.Equal("UC3SyT4_WLHzN7JmHQwKQZww", detail.SubscribeChannelId);
        Assert.Equal("1040만", detail.SubscriberCountText);
        Assert.Equal("월간 시청자 2570만명", detail.MonthlyListenerCountText);
        Assert.Equal("EgIIGxgA", detail.SubscribeParams);
        Assert.Equal("RDAOshuffle", detail.ShufflePlaylistId);
        Assert.Equal("wAEB8gECGAE%3D", detail.ShuffleParams);
        Assert.Equal("RDEMradio", detail.RadioPlaylistId);
        Assert.Equal("wAEB", detail.RadioParams);
    }

    [Fact]
    public void ArtistDetail_FallsBackToEndpointChannelIdThenBrowseId()
    {
        const string withEndpointOnly = """
        { "header": { "musicImmersiveHeaderRenderer": { "title": { "runs": [ { "text": "A" } ] },
          "subscriptionButton": { "subscribeButtonRenderer": {
            "onSubscribeEndpoints": [ { "subscribeEndpoint": { "channelIds": [ "UCfromEndpoint" ], "params": "legacy" } } ] } } } } }
        """;
        var detail = LibraryAndDetailParsers.ParseArtistDetail(withEndpointOnly, "UCbrowse");
        Assert.Equal("UCfromEndpoint", detail.SubscribeChannelId);
        Assert.Equal("legacy", detail.SubscribeParams);

        const string noSubscribeButton = """
        { "header": { "musicImmersiveHeaderRenderer": { "title": { "runs": [ { "text": "A" } ] } } } }
        """;
        Assert.Equal("UCbrowse", LibraryAndDetailParsers.ParseArtistDetail(noSubscribeButton, "UCbrowse").SubscribeChannelId);
    }

    [Theory]
    [InlineData("https://yt3.googleusercontent.com/abc=w60-h60-p-l90-rj", "https://yt3.googleusercontent.com/abc=w544-h544-l90-rj")]
    [InlineData("https://yt3.googleusercontent.com/abc=w120-h120-l90-rj", "https://yt3.googleusercontent.com/abc=w544-h544-l90-rj")]
    [InlineData("https://lh3.googleusercontent.com/abc=s120", "https://lh3.googleusercontent.com/abc=w544-h544-l90-rj")]
    [InlineData("https://yt3.ggpht.com/abc=s88-c-k", "https://yt3.ggpht.com/abc=w544-h544-l90-rj")]
    [InlineData("https://i.ytimg.com/vi/x/hqdefault.jpg", "https://i.ytimg.com/vi/x/hqdefault.jpg")]
    public void NormalizeThumbnailUrl_ResizesAllGoogleusercontentHosts(string input, string expected)
    {
        Assert.Equal(expected, JsonElementExtensions.NormalizeThumbnailUrl(input, 544));
    }

    private const string VisitorData = "CgtVaWZ4ZGZYb3pKSSiAqZ_JBjIKCgJLUhIEGgAgMw%3D%3D";

    [Fact]
    public void Bootstrap_ReadsVisitorDataAndClientVersionFromCurrentLayout()
    {
        // root[0][2][0] is a one-element array; the config array is root[0][2][0][0].
        var config = string.Join(",", Enumerable.Range(0, 17).Select(i => i switch
        {
            13 => $"\"{VisitorData}\"",
            16 => "\"1.20261124.13.00\"",
            _ => "null"
        }));
        var json = $"[[null,null,[[[{config}]],null,null,null,null,null,\"{VisitorData}\"]]]";

        using var doc = System.Text.Json.JsonDocument.Parse(BootstrapParser.StripXssiPrefix(")]}'\n" + json));
        Assert.True(BootstrapParser.TryExtract(doc.RootElement, out var visitor, out var version));
        Assert.Equal(VisitorData, visitor);
        Assert.Equal("1.20261124.13.00", version);
    }

    [Fact]
    public void Bootstrap_FindsVisitorDataWhenPositionsMove()
    {
        var json = $"[[[\"x\",[null,[\"{VisitorData}\"]]]]]";
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.True(BootstrapParser.TryExtract(doc.RootElement, out var visitor, out var version));
        Assert.Equal(VisitorData, visitor);
        Assert.Null(version);
    }
}
