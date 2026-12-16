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

    private const string SongRow = """
        { "musicResponsiveListItemRenderer": {
            "playlistItemData": { "videoId": "vid1" },
            "flexColumns": [
              { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Song 1",
                "navigationEndpoint": { "watchEndpoint": { "videoId": "vid1" } } } ] } } },
              { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "노래" } ] } } } ] } }
        """;

    [Fact]
    public void Feed_ReadsItemSectionRowsCorrectionAndNotice()
    {
        var json = $$"""
        { "contents": { "tabbedSearchResultsRenderer": { "tabs": [ { "tabRenderer": { "content": { "sectionListRenderer": { "contents": [
          { "itemSectionRenderer": { "contents": [
            { "showingResultsForRenderer": {
                "correctedQuery": { "runs": [ { "text": "아이유" } ] },
                "correctedQueryEndpoint": { "searchEndpoint": { "query": "아이유" } },
                "originalQuery": { "runs": [ { "text": "아이유ㅇ" } ] },
                "originalQueryEndpoint": { "searchEndpoint": { "query": "아이유ㅇ" } } } },
            { "messageRenderer": { "text": { "runs": [ { "text": "일부 결과를 표시할 수 없습니다" } ] } } },
            {{SongRow}}
          ] } }
        ] } } } } ] } } }
        """;

        var page = BrowseFeedParser.Parse(json);

        Assert.Equal(new Boombox.Core.Models.SearchCorrection("아이유", "아이유ㅇ", AutoCorrected: true), page.Correction);
        Assert.Equal("일부 결과를 표시할 수 없습니다", page.Notice);
        var section = Assert.Single(page.Sections);
        Assert.Equal("vid1", Assert.Single(section.Items).Track?.VideoId);
    }

    [Fact]
    public void Feed_CollectsLooseSearchResultsInOneSection()
    {
        // Unified search sends each loose result in its own itemSectionRenderer.
        const string albumRow = """
            { "musicResponsiveListItemRenderer": {
                "navigationEndpoint": { "browseEndpoint": { "browseId": "MPREb_album",
                  "browseEndpointContextSupportedConfigs": { "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ALBUM" } } } },
                "flexColumns": [
                  { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Album 1" } ] } } },
                  { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "싱글" } ] } } } ] } }
            """;
        static string Loose(string row) => $$"""{ "itemSectionRenderer": { "contents": [ {{row}} ] } }""";
        var shelf = $$"""
            { "musicShelfRenderer": { "title": { "runs": [ { "text": "다시 듣기" } ] }, "contents": [ {{SongRow}} ] } }
            """;
        var json = $$"""
        { "contents": { "tabbedSearchResultsRenderer": { "tabs": [ { "tabRenderer": { "content": { "sectionListRenderer": { "contents": [
          {{Loose(albumRow)}}, {{Loose(SongRow)}}, {{shelf}}, {{Loose(SongRow.Replace("vid1", "vid2"))}}
        ] } } } } ] } } }
        """;

        var sections = BrowseFeedParser.Parse(json).Sections;

        Assert.Equal(["", "다시 듣기"], sections.Select(static s => s.Title));
        Assert.Equal([true, false], sections.Select(static s => s.IsLooseRows));

        // Every result is kept, in order, whatever its kind.
        Assert.Equal("MPREb_album", sections[0].Items[0].BrowseId);
        Assert.Equal([null, "vid1", "vid2"], sections[0].Items.Select(static i => i.Track?.VideoId));
    }

    [Fact]
    public void Feed_ReadsMusicShelfContinuation()
    {
        var json = $$"""
        { "continuationContents": { "musicShelfContinuation": {
            "contents": [ {{SongRow}} ],
            "continuations": [ { "nextContinuationData": { "continuation": "NEXT_TOKEN" } } ] } } }
        """;

        var page = BrowseFeedParser.Parse(json);

        Assert.Equal("NEXT_TOKEN", page.ContinuationToken);
        Assert.Single(Assert.Single(page.Sections).Items);
    }

    [Fact]
    public void Feed_ReadsGridContinuationAndRootSectionList()
    {
        const string card = """
            { "musicTwoRowItemRenderer": {
                "title": { "runs": [ { "text": "Album" } ] },
                "navigationEndpoint": { "browseEndpoint": { "browseId": "MPREb_1",
                  "browseEndpointContextSupportedConfigs": { "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ALBUM" } } } } } }
            """;

        var grid = BrowseFeedParser.Parse($$"""
            { "continuationContents": { "gridContinuation": { "items": [ {{card}} ],
              "continuations": [ { "nextContinuationData": { "continuation": "GRID_NEXT" } } ] } } }
            """);
        Assert.Equal("GRID_NEXT", grid.ContinuationToken);
        Assert.Single(Assert.Single(grid.Sections).Items);

        var related = BrowseFeedParser.Parse($$"""
            { "contents": { "sectionListRenderer": { "contents": [
              { "musicCarouselShelfRenderer": {
                  "header": { "musicCarouselShelfBasicHeaderRenderer": { "title": { "runs": [ { "text": "비슷한 곡" } ] } } },
                  "contents": [ {{card}} ] } } ] } } }
            """);
        Assert.Equal("비슷한 곡", Assert.Single(related.Sections).Title);
    }

    [Fact]
    public void Feed_UsesShelfContinuationOnlyForSingleShelfPages()
    {
        const string shelf = """
          { "musicShelfRenderer": { "contents": [ ROW ],
              "continuations": [ { "nextContinuationData": { "continuation": "SHELF_NEXT" } } ] } }
        """;
        string Page(string contents) => $$"""
            { "contents": { "singleColumnBrowseResultsRenderer": { "tabs": [ { "tabRenderer": { "content": { "sectionListRenderer": { "contents": [
              {{contents}}
            ] } } } } ] } } }
            """;
        var shelfJson = shelf.Replace("ROW", SongRow);
        const string carousel = """
          { "musicCarouselShelfRenderer": { "contents": [ { "musicTwoRowItemRenderer": { "title": { "runs": [ { "text": "A" } ] },
            "navigationEndpoint": { "browseEndpoint": { "browseId": "MPREb_1" } } } } ] } }
        """;

        // A page that is just one shelf pages by it; a feed of several shelves (home) does not.
        Assert.Equal("SHELF_NEXT", BrowseFeedParser.Parse(Page(shelfJson)).ContinuationToken);
        Assert.Null(BrowseFeedParser.Parse(Page(carousel + "," + shelfJson)).ContinuationToken);
        Assert.Equal("SHELF_NEXT", BrowseFeedParser.Parse(Page(carousel + "," + shelfJson), shelfContinuationIsPage: true).ContinuationToken);
    }

    [Fact]
    public void WatchNext_IgnoresUnselectableTabs()
    {
        const string json = """
        { "contents": { "singleColumnMusicWatchNextResultsRenderer": { "tabbedRenderer": { "watchNextTabbedResultsRenderer": { "tabs": [
          { "tabRenderer": { "content": { "musicQueueRenderer": { "content": { "playlistPanelRenderer": {
              "contents": [],
              "continuations": [ { "nextRadioContinuationData": { "continuation": "RADIO_NEXT" } } ] } } } } } },
          { "tabRenderer": { "unselectable": true, "endpoint": { "browseEndpoint": { "browseId": "MPLYt_disabled" } } } },
          { "tabRenderer": { "endpoint": { "browseEndpoint": { "browseId": "MPTRt_related" } } } }
        ] } } } } }
        """;

        var result = QueueParser.ParseWatchNext(json);

        Assert.Null(result.LyricsBrowseId);
        Assert.Equal("MPTRt_related", result.RelatedBrowseId);
        Assert.Equal("RADIO_NEXT", result.ContinuationToken);
    }

    [Theory]
    [InlineData("RDTMAK5uy_mymix", true)]
    [InlineData("RDEMartistmix", true)]
    [InlineData("RDAMVMvideo", true)]
    [InlineData("RDCLAK5uy_curated", false)]
    [InlineData("PLnormal", false)]
    public void TwoRowItem_RdPlaylistsAreMixes(string playlistId, bool isMix)
    {
        var json = $$"""
        { "title": { "runs": [ { "text": "나만의 믹스" } ] },
          "navigationEndpoint": { "watchPlaylistEndpoint": { "playlistId": "{{playlistId}}", "params": "wAEB" } } }
        """;
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        var item = RendererParsers.ParseTwoRowItem(doc.RootElement);

        Assert.NotNull(item);
        Assert.Equal(isMix ? Boombox.Core.Models.BrowseItemKind.Mix : Boombox.Core.Models.BrowseItemKind.Playlist, item!.Kind);
        Assert.Equal(playlistId, item.PlaylistId);
        if (isMix)
        {
            Assert.Equal("wAEB", item.WatchParams);
        }
    }

    [Fact]
    public void TwoRowItem_MixWithSeedVideoKeepsTheSeed()
    {
        const string json = """
        { "title": { "runs": [ { "text": "아이유 믹스" } ] },
          "navigationEndpoint": { "watchEndpoint": { "videoId": "seed1", "playlistId": "RDEMabc" } } }
        """;
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        var item = RendererParsers.ParseTwoRowItem(doc.RootElement)!;

        Assert.Equal(Boombox.Core.Models.BrowseItemKind.Mix, item.Kind);
        Assert.Equal("seed1", item.Track?.VideoId);
    }

    [Fact]
    public void LibraryPlaylists_OwnedOnlyWhenMenuOffersEditOrDelete()
    {
        const string json = """
        { "contents": { "grid": { "items": [
          { "musicTwoRowItemRenderer": { "title": { "runs": [ { "text": "Mine" } ] },
              "navigationEndpoint": { "browseEndpoint": { "browseId": "VLPLmine" } },
              "menu": { "menuRenderer": { "items": [ { "menuNavigationItemRenderer": {
                  "navigationEndpoint": { "playlistEditEndpoint": { "playlistId": "PLmine" } } } } ] } } } },
          { "musicTwoRowItemRenderer": { "title": { "runs": [ { "text": "Saved" } ] },
              "navigationEndpoint": { "browseEndpoint": { "browseId": "VLPLsaved" } },
              "menu": { "menuRenderer": { "items": [] } } } }
        ] } } }
        """;

        var playlists = LibraryAndDetailParsers.ParseLibraryPlaylists(json);

        Assert.True(playlists.Single(p => p.PlaylistId == "PLmine").IsOwned);
        Assert.False(playlists.Single(p => p.PlaylistId == "PLsaved").IsOwned);
    }

    [Fact]
    public void UnifiedSearch_MarksTopResultAndShelfFilterParams()
    {
        var json = $$"""
        { "contents": { "tabbedSearchResultsRenderer": { "tabs": [ { "tabRenderer": { "content": { "sectionListRenderer": { "contents": [
          { "musicCardShelfRenderer": {
              "title": { "runs": [ { "text": "아이유" } ] },
              "onTap": { "browseEndpoint": { "browseId": "UCiu",
                "browseEndpointContextSupportedConfigs": { "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ARTIST" } } } },
              "contents": [ {{SongRow}} ] } },
          { "musicShelfRenderer": {
              "title": { "runs": [ { "text": "노래" } ] },
              "contents": [ {{SongRow}} ],
              "bottomEndpoint": { "searchEndpoint": { "query": "아이유", "params": "SONGS_PARAMS" } } } }
        ] } } } } ] } } }
        """;

        var page = BrowseFeedParser.Parse(json);

        Assert.True(page.Sections[0].IsTopResult);
        Assert.Equal(Boombox.Core.Models.BrowseItemKind.Artist, page.Sections[0].Items[0].Kind);
        Assert.False(page.Sections[1].IsTopResult);
        Assert.Equal("SONGS_PARAMS", page.Sections[1].MoreSearchParams);
    }

    [Fact]
    public void UnifiedSearch_TopResultKeepsLinkedSubtitle()
    {
        var json = """
        { "contents": { "tabbedSearchResultsRenderer": { "tabs": [ { "tabRenderer": { "content": { "sectionListRenderer": { "contents": [
          { "musicCardShelfRenderer": {
              "title": { "runs": [ { "text": "Love wins all" } ] },
              "subtitle": { "runs": [ { "text": "노래" }, { "text": " • " },
                { "text": "아이유", "navigationEndpoint": { "browseEndpoint": { "browseId": "UCiu",
                  "browseEndpointContextSupportedConfigs": { "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ARTIST" } } } } },
                { "text": " • " }, { "text": "4:32" } ] },
              "onTap": { "watchEndpoint": { "videoId": "lwa" } } } }
        ] } } } } ] } } }
        """;

        var top = BrowseFeedParser.Parse(json).Sections[0].Items[0];
        var (label, details) = Boombox.ViewModels.SearchResultGroups.SplitTypeLabel(top);

        Assert.Equal("노래", label);
        Assert.Contains(details, static r => r.Text == "아이유" && r.IsLink);
    }

    [Fact]
    public void Suggestions_ReadHistoryTextAndEntityRows()
    {
        var json = $$"""
        { "contents": [
          { "searchSuggestionsSectionRenderer": { "contents": [
            { "historySuggestionRenderer": {
                "suggestion": { "runs": [ { "text": "아이유" } ] },
                "navigationEndpoint": { "searchEndpoint": { "query": "아이유" } },
                "serviceEndpoint": { "feedbackEndpoint": { "feedbackToken": "HIST_TOKEN" } } } },
            { "searchSuggestionRenderer": {
                "suggestion": { "runs": [ { "text": "아이유 " }, { "text": "라일락" } ] },
                "navigationEndpoint": { "searchEndpoint": { "query": "아이유 라일락" } } } },
            { "searchSuggestionRenderer": { "suggestion": { "runs": [ { "text": "아이유" } ] } } }
          ] } },
          { "searchSuggestionsSectionRenderer": { "contents": [ {{SongRow}} ] } }
        ] }
        """;

        var items = SearchParser.ParseSuggestionItems(json);

        Assert.Equal(3, items.Count);
        Assert.Equal(Boombox.Core.Models.SearchSuggestionKind.History, items[0].Kind);
        Assert.Equal("HIST_TOKEN", items[0].FeedbackToken);
        Assert.Equal("아이유 라일락", items[1].Query);
        Assert.Equal(Boombox.Core.Models.SearchSuggestionKind.Entity, items[2].Kind);
        Assert.Equal("vid1", items[2].Item?.Track?.VideoId);
    }

    [Fact]
    public void Charts_ReadCountryChoicesFromFrameworkUpdates()
    {
        const string json = """
        { "frameworkUpdates": { "entityBatchUpdate": { "mutations": [
          { "payload": { "musicFormBooleanChoice": { "opaqueToken": "ZZ" } } },
          { "payload": { "musicFormBooleanChoice": { "opaqueToken": "KR", "selected": true } } },
          { "payload": { "musicFormBooleanChoice": { "opaqueToken": "US" } } },
          { "payload": { "somethingElse": { } } }
        ] } } }
        """;

        var page = BrowseFeedParser.Parse(json);

        Assert.Equal(["ZZ", "KR", "US"], page.CountryOptions);
        Assert.Equal("KR", page.SelectedCountry);
    }

    [Fact]
    public void CollectionDetail_ReadsLibraryTogglePrivacyExplicitAndRelatedShelves()
    {
        const string json = """
        { "contents": { "twoColumnBrowseResultsRenderer": {
            "tabs": [ { "tabRenderer": { "content": { "sectionListRenderer": { "contents": [
              { "musicResponsiveHeaderRenderer": {
                  "title": { "runs": [ { "text": "Album" } ] },
                  "subtitleBadge": [ { "musicInlineBadgeRenderer": { "icon": { "iconType": "MUSIC_EXPLICIT_BADGE" } } } ],
                  "buttons": [ { "toggleButtonRenderer": {
                      "isToggled": true,
                      "defaultIcon": { "iconType": "LIBRARY_ADD" },
                      "defaultServiceEndpoint": { "likeEndpoint": { "status": "LIKE", "target": { "playlistId": "OLAK5uy_x" } } },
                      "toggledServiceEndpoint": { "likeEndpoint": { "status": "INDIFFERENT", "target": { "playlistId": "OLAK5uy_x" } } } } } ] } } ] } } } } ],
            "secondaryContents": { "sectionListRenderer": { "contents": [
              { "musicShelfRenderer": { "contents": [] } },
              { "musicCarouselShelfRenderer": {
                  "header": { "musicCarouselShelfBasicHeaderRenderer": { "title": { "runs": [ { "text": "다른 버전" } ] } } },
                  "contents": [ { "musicTwoRowItemRenderer": { "title": { "runs": [ { "text": "B" } ] },
                    "navigationEndpoint": { "browseEndpoint": { "browseId": "MPREb_2" } } } } ] } } ] } } } },
          "header": { "musicEditablePlaylistDetailHeaderRenderer": { "editHeader": { "musicPlaylistEditHeaderRenderer": { "privacy": "UNLISTED" } } } } }
        """;

        var detail = LibraryAndDetailParsers.ParseCollectionDetail(json, "MPREb_1");

        Assert.Equal(new Boombox.Core.Models.CollectionLibraryToggle(true, "OLAK5uy_x", null, null), detail.LibraryToggle);
        Assert.Equal("UNLISTED", detail.PrivacyStatus);
        Assert.True(detail.IsExplicit);
        Assert.Equal("다른 버전", Assert.Single(detail.RelatedSections).Title);
    }

    [Theory]
    [InlineData("22곡", "•", "2시간 7분", "자동 재생목록 • 2026", "22곡 · 2시간 7분")]
    [InlineData("22 songs", "•", "2 hours, 7 minutes", "자동 재생목록 • 2026", "22 songs · 2 hours, 7 minutes")]
    [InlineData("조회수 1.2만회 • 트랙 25개", "•", "1시간 20분", "자동 재생목록 • 2026 · 조회수 1.2만회", "트랙 25개 · 1시간 20분")]
    [InlineData("12 songs", "", "", "자동 재생목록 • 2026", "12 songs")]
    [InlineData("", "", "", "자동 재생목록 • 2026", null)]
    public void CollectionHeader_KeepsCountAndLengthOutOfTheSubtitle(
        string first, string separator, string last, string subtitle, string? stats)
    {
        var json = $$"""
        { "contents": { "twoColumnBrowseResultsRenderer": { "tabs": [ { "tabRenderer": { "content": { "sectionListRenderer": { "contents": [
          { "musicResponsiveHeaderRenderer": {
              "title": { "runs": [ { "text": "T" } ] },
              "subtitle": { "runs": [ { "text": "자동 재생목록" }, { "text": " • " }, { "text": "2026" } ] },
              "secondSubtitle": { "runs": [ { "text": "{{first}}" }, { "text": " {{separator}} " }, { "text": "{{last}}" } ] } } }
        ] } } } } ] } } }
        """;

        var detail = LibraryAndDetailParsers.ParseCollectionDetail(json, "VLLM");

        Assert.Equal(subtitle, detail.Subtitle);
        Assert.Equal(stats, detail.ServerStats);
        Assert.Equal("2026", detail.YearText);
    }

    [Theory]
    [InlineData("musicPlaylistShelfContinuation")]
    [InlineData("musicShelfContinuation")]
    public void Collection_ReadsLaterPagesOfEitherShelf(string shelf)
    {
        // A repeated song and one the server greys out are both rows of their own.
        static string Row(string id, string policy = "") =>
            """{ "musicResponsiveListItemRenderer": { """ + policy + $"\"playlistItemData\": {{ \"videoId\": \"{id}\" }}," +
            """ "flexColumns": [ { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Song" } ] } } } ] } }""";
        var json = $$"""
        { "continuationContents": { "{{shelf}}": {
          "contents": [ {{Row("a")}}, {{Row("a")}}, {{Row("b", "\"musicItemRendererDisplayPolicy\": \"MUSIC_ITEM_RENDERER_DISPLAY_POLICY_GREY_OUT\",")}} ],
          "continuations": [ { "nextContinuationData": { "continuation": "NEXT" } } ] } } }
        """;

        var page = LibraryAndDetailParsers.ParseCollectionDetail(json, "VLLM");

        Assert.Equal(["a", "a", "b"], page.Tracks.Select(static t => t.VideoId));
        Assert.False(page.Tracks[2].IsAvailable);
        Assert.Equal("NEXT", page.ContinuationToken);
        Assert.Equal(0, page.SkippedItemCount);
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

    [Fact]
    public void WatchNext_ReadsQueueChipsAndSourceTitle()
    {
        const string json = """
        {
          "contents": { "singleColumnMusicWatchNextResultsRenderer": { "tabbedRenderer": { "watchNextTabbedResultsRenderer": { "tabs": [
            { "tabRenderer": { "content": { "musicQueueRenderer": {
              "content": { "playlistPanelRenderer": {
                "title": "믹스 - 아이유",
                "playlistId": "RDAMVMabc",
                "contents": []
              } },
              "subHeaderChipCloud": { "chipCloudRenderer": { "chips": [
                { "chipCloudChipRenderer": { "text": { "runs": [ { "text": "전체" } ] }, "isSelected": true,
                  "navigationEndpoint": { "queueUpdateCommand": { "fetchContentsCommand": { "watchEndpoint": { "playlistId": "RDAMVMabc", "params": "P0" } } } } } },
                { "chipCloudChipRenderer": { "text": { "runs": [ { "text": "숨은 명곡" } ] },
                  "navigationEndpoint": { "queueUpdateCommand": { "fetchContentsCommand": { "watchEndpoint": { "playlistId": "RDAMVMabc", "params": "P1" } } } } } }
              ] } }
            } } } }
          ] } } } }
        }
        """;

        var result = QueueParser.ParseWatchNext(json);

        Assert.Equal("믹스 - 아이유", result.SourceTitle);
        Assert.Equal(2, result.Chips.Count);
        Assert.True(result.Chips[0].IsSelected);
        Assert.Equal("숨은 명곡", result.Chips[1].Title);
        Assert.Equal("RDAMVMabc", result.Chips[1].PlaylistId);
        Assert.Equal("P1", result.Chips[1].Params);
        Assert.False(result.Chips[1].IsSelected);
    }

    [Fact]
    public void QueueState_ReplaceUpcomingKeepsPlayedAndCurrentTracks()
    {
        static Boombox.Core.Models.Track T(string id) => new(id, id, [new Boombox.Core.Models.ArtistRef("A")]);

        var state = new Boombox.Playback.QueueOrderState();
        state.SetQueue([T("a"), T("b"), T("c"), T("d")], startIndex: 1);

        var added = state.ReplaceUpcoming([T("b"), T("x"), T("y")]);

        Assert.Equal(2, added);
        Assert.Equal(["a", "b", "x", "y"], state.Items.Select(t => t.VideoId));
        Assert.Equal(1, state.CurrentIndex);
    }

    [Fact]
    public void ResponsiveTrack_ReadsExplicitBadgeAndDislike()
    {
        const string json = """
        {
          "playlistItemData": { "videoId": "vid1" },
          "flexColumns": [
            { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Song" } ] } } },
            { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Artist" } ] } } }
          ],
          "badges": [ { "musicInlineBadgeRenderer": { "icon": { "iconType": "MUSIC_EXPLICIT_BADGE" } } } ],
          "menu": { "menuRenderer": { "topLevelButtons": [ { "likeButtonRenderer": { "likeStatus": "DISLIKE" } } ] } }
        }
        """;
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        var track = RendererParsers.ParseResponsiveTrack(doc.RootElement);

        Assert.NotNull(track);
        Assert.True(track!.IsExplicit);
        Assert.True(track.IsDisliked);
        Assert.False(track.IsLiked);
    }

    [Fact]
    public void ResponsiveTrack_ReadsRankIndexPlaysAvailabilityAndMenuTokens()
    {
        const string json = """
        {
          "playlistItemData": { "videoId": "vid1" },
          "musicItemRendererDisplayPolicy": "MUSIC_ITEM_RENDERER_DISPLAY_POLICY_GREY_OUT",
          "index": { "runs": [ { "text": "7" } ] },
          "customIndexColumn": { "musicCustomIndexColumnRenderer": { "text": { "runs": [ { "text": "3" } ] }, "icon": { "iconType": "ARROW_DROP_UP" } } },
          "flexColumns": [
            { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Song" } ] } } },
            { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Artist" } ] } } },
            { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "1.2억회 재생" } ] } } }
          ],
          "menu": { "menuRenderer": { "items": [
            { "toggleMenuServiceItemRenderer": {
                "defaultIcon": { "iconType": "LIBRARY_ADD" },
                "defaultServiceEndpoint": { "feedbackEndpoint": { "feedbackToken": "ADD" } },
                "toggledServiceEndpoint": { "feedbackEndpoint": { "feedbackToken": "REMOVE" } } } },
            { "menuServiceItemRenderer": {
                "text": { "runs": [ { "text": "기록에서 삭제" } ] },
                "icon": { "iconType": "REMOVE_FROM_HISTORY" },
                "serviceEndpoint": { "feedbackEndpoint": { "feedbackToken": "HIST" } } } },
            { "menuServiceItemRenderer": {
                "text": { "runs": [ { "text": "다음에 재생" } ] },
                "serviceEndpoint": { "queueAddEndpoint": {} } } }
          ] } }
        }
        """;
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        var track = RendererParsers.ParseResponsiveTrack(doc.RootElement)!;

        Assert.False(track.IsAvailable);
        Assert.Equal("3", track.RankText);
        Assert.Equal("up", track.RankTrend);
        Assert.Equal("7", track.IndexText);
        Assert.Equal("1.2억회 재생", track.PlayCountText);
        Assert.False(track.IsInLibrary);
        Assert.Equal("ADD", track.LibraryAddToken);
        Assert.Equal("REMOVE", track.LibraryRemoveToken);
        var action = Assert.Single(track.FeedbackActions);
        Assert.Equal("기록에서 삭제", action.Text);
        Assert.Equal("HIST", action.FeedbackToken);
    }

    [Theory]
    [InlineData("""{ "feedbackResponses": [ { "isProcessed": true } ] }""", true)]
    [InlineData("""{ "feedbackResponses": [ { "isProcessed": true }, { "isProcessed": false } ] }""", false)]
    [InlineData("""{ "feedbackResponses": [ {} ] }""", false)]
    [InlineData("""{ "feedbackResponses": [] }""", false)]
    [InlineData("""{ "responseContext": {} }""", false)]
    [InlineData("", false)]
    public void Feedback_SucceedsOnlyWhenEveryTokenWasProcessed(string json, bool expected)
        => Assert.Equal(expected, FeedbackParser.AllProcessed(json));

    [Theory]
    [InlineData("OLAK5uy_abc", "RDAMPLOLAK5uy_abc")]
    [InlineData("VLPL123", "RDAMPLPL123")]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void CollectionRadioId_IsBuiltFromThePlaylistId(string? playlistId, string? expected)
        => Assert.Equal(expected, Boombox.Playback.QueueOrderState.CollectionRadioId(playlistId));

    [Fact]
    public void ResponsiveTrack_LibraryRemoveIconMeansSaved()
    {
        const string json = """
        {
          "playlistItemData": { "videoId": "vid2" },
          "flexColumns": [ { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Song" } ] } } } ],
          "menu": { "menuRenderer": { "items": [
            { "toggleMenuServiceItemRenderer": {
                "defaultIcon": { "iconType": "BOOKMARK" },
                "defaultServiceEndpoint": { "feedbackEndpoint": { "feedbackToken": "REMOVE" } },
                "toggledServiceEndpoint": { "feedbackEndpoint": { "feedbackToken": "ADD" } } } }
          ] } }
        }
        """;
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        var track = RendererParsers.ParseResponsiveTrack(doc.RootElement)!;

        Assert.True(track.IsAvailable);
        Assert.True(track.IsInLibrary);
        Assert.Equal("REMOVE", track.LibraryRemoveToken);
        Assert.Equal("ADD", track.LibraryAddToken);
    }

    [Fact]
    public void Menu_KeepToggleBecomesFeedbackActionAndBookmarkIsLibrary()
    {
        const string json = """
        {
          "playlistItemData": { "videoId": "vid3" },
          "flexColumns": [ { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Song" } ] } } } ],
          "menu": { "menuRenderer": { "items": [
            { "toggleMenuServiceItemRenderer": {
                "defaultText": { "runs": [ { "text": "다시 듣기에 고정" } ] }, "defaultIcon": { "iconType": "KEEP" },
                "defaultServiceEndpoint": { "feedbackEndpoint": { "feedbackToken": "PIN" } },
                "toggledText": { "runs": [ { "text": "다시 듣기에서 고정 해제" } ] }, "toggledIcon": { "iconType": "KEEP_OFF" },
                "toggledServiceEndpoint": { "feedbackEndpoint": { "feedbackToken": "UNPIN" } }, "isToggled": false } },
            { "toggleMenuServiceItemRenderer": {
                "defaultText": { "runs": [ { "text": "보관함에 저장" } ] }, "defaultIcon": { "iconType": "BOOKMARK_BORDER" },
                "defaultServiceEndpoint": { "feedbackEndpoint": { "feedbackToken": "SAVE" } },
                "toggledText": { "runs": [ { "text": "보관함에서 삭제" } ] }, "toggledIcon": { "iconType": "BOOKMARK" },
                "toggledServiceEndpoint": { "feedbackEndpoint": { "feedbackToken": "UNSAVE" } }, "isToggled": false } }
          ] } }
        }
        """;
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        var track = RendererParsers.ParseResponsiveTrack(doc.RootElement)!;

        var keep = Assert.Single(track.FeedbackActions);
        Assert.Equal("다시 듣기에 고정", keep.Text);
        Assert.Equal("PIN", keep.FeedbackToken);
        Assert.False(track.IsInLibrary);
        Assert.Equal("SAVE", track.LibraryAddToken);
        Assert.Equal("UNSAVE", track.LibraryRemoveToken);
    }

    [Fact]
    public void Search_ReadsSelectedLibraryTabAndSourceTabs()
    {
        const string json = """
        { "contents": { "tabbedSearchResultsRenderer": { "tabs": [
          { "tabRenderer": { "title": "YT Music", "selected": false,
              "endpoint": { "searchEndpoint": { "query": "q", "params": "agIYAQ%3D%3D" } },
              "content": { "sectionListRenderer": { "continuations": [ { "reloadContinuationData": { "continuation": "X" } } ] } } } },
          { "tabRenderer": { "title": "보관함", "selected": true,
              "endpoint": { "searchEndpoint": { "query": "q", "params": "agIYAg%3D%3D" } },
              "content": { "sectionListRenderer": { "contents": [
                { "musicShelfRenderer": { "title": { "runs": [ { "text": "노래" } ] }, "contents": [
                  { "musicResponsiveListItemRenderer": { "playlistItemData": { "videoId": "v1" },
                    "flexColumns": [ { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Song" } ] } } } ] } } ] } } ] } } } }
        ] } } }
        """;

        var page = BrowseFeedParser.Parse(json);

        Assert.Equal(2, page.SearchTabs.Count);
        Assert.True(page.SearchTabs[1].IsSelected);
        Assert.Equal("agIYAg%3D%3D", page.SearchTabs[1].Params);
        Assert.Single(page.Sections);
        Assert.Equal("노래", page.Sections[0].Title);
    }

    [Fact]
    public void Library_ReadsSortFilterButtonOptions()
    {
        const string json = """
        { "contents": { "singleColumnBrowseResultsRenderer": { "tabs": [ { "tabRenderer": { "content": { "sectionListRenderer": {
          "header": { "musicSideAlignedItemRenderer": { "endItems": [ { "musicSortFilterButtonRenderer": {
            "title": { "runs": [ { "text": "최근에 저장됨" } ] },
            "menu": { "musicMultiSelectMenuRenderer": { "options": [
              { "musicMultiSelectMenuItemRenderer": { "title": { "runs": [ { "text": "최근에 저장됨" } ] },
                "selectedCommand": { "commandExecutorCommand": { "commands": [ { "browseSectionListReloadEndpoint": { "continuation": { "reloadContinuationData": { "continuation": "RECENT" } } } } ] } } } },
              { "musicMultiSelectMenuItemRenderer": { "title": { "runs": [ { "text": "가나다순" } ] },
                "selectedCommand": { "commandExecutorCommand": { "commands": [
                  { "musicCheckboxFormItemMutatedCommand": { "newCheckedState": true } },
                  { "browseSectionListReloadEndpoint": { "continuation": { "reloadContinuationData": { "continuation": "AZ" } } } } ] } } } }
            ] } } } } ] } },
          "contents": [] } } } } ] } } }
        """;

        var page = BrowseFeedParser.Parse(json);

        Assert.Equal(2, page.SortOptions.Count);
        Assert.True(page.SortOptions[0].IsSelected);
        Assert.Equal("AZ", page.SortOptions[1].ReloadContinuation);
        Assert.False(page.SortOptions[1].IsSelected);
    }

    [Fact]
    public void Collection_ReadsReloadChipsPlaylistSortAndReloadedTracks()
    {
        const string detailJson = """
        { "contents": { "twoColumnBrowseResultsRenderer": { "secondaryContents": { "sectionListRenderer": {
          "header": { "chipCloudRenderer": { "chips": [
            { "chipCloudChipRenderer": { "text": { "runs": [ { "text": "파티" } ] },
              "navigationEndpoint": { "browseSectionListReloadEndpoint": { "continuation": { "reloadContinuationData": { "continuation": "PARTY" } } } } } } ] } },
          "contents": [ { "musicPlaylistShelfRenderer": {
            "header": { "musicSideAlignedItemRenderer": { "startItems": [ { "sortFilterSubMenuRenderer": { "subMenuItems": [
              { "title": "수동 정렬", "selected": true, "serviceEndpoint": { "playlistEditEndpoint": { "playlistId": "PL1", "actions": [ { "action": "ACTION_SET_PLAYLIST_VIDEO_ORDER", "playlistVideoOrder": 0 } ], "params": "CAE%3D" } } },
              { "title": "제목", "selected": false, "serviceEndpoint": { "playlistEditEndpoint": { "playlistId": "PL1", "actions": [ { "action": "ACTION_SET_PLAYLIST_DYNAMIC_SORT_PREFERENCE", "playlistDynamicSortPreference": 1 } ] } } }
            ] } } ] } },
            "contents": [] } } ] } } } } }
        """;
        const string reloadJson = """
        { "continuationContents": { "sectionListContinuation": { "contents": [ { "musicPlaylistShelfRenderer": { "contents": [
          { "musicResponsiveListItemRenderer": { "playlistItemData": { "videoId": "p1" },
            "flexColumns": [ { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Party song" } ] } } } ] } } ] } } ] } } }
        """;

        var detail = LibraryAndDetailParsers.ParseCollectionDetail(detailJson, "VLPL1");
        var reloaded = LibraryAndDetailParsers.ParseCollectionDetail(reloadJson, "VLPL1");

        var chip = Assert.Single(detail.FilterChips);
        Assert.Equal("PARTY", chip.ReloadContinuation);
        Assert.Equal(2, detail.SortOptions.Count);
        Assert.True(detail.SortOptions[0].IsSelected);
        Assert.Contains("ACTION_SET_PLAYLIST_DYNAMIC_SORT_PREFERENCE", detail.SortOptions[1].EditEndpointJson);
        Assert.Equal("p1", Assert.Single(reloaded.Tracks).VideoId);
    }

    [Fact]
    public void Search_TopCardReadsShuffleAndMixButtons()
    {
        const string json = """
        { "contents": { "tabbedSearchResultsRenderer": { "tabs": [ { "tabRenderer": { "selected": true, "content": { "sectionListRenderer": { "contents": [
          { "musicCardShelfRenderer": {
            "title": { "runs": [ { "text": "아이유", "navigationEndpoint": { "browseEndpoint": { "browseId": "UC1",
              "browseEndpointContextSupportedConfigs": { "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ARTIST" } } } } } ] },
            "subtitle": { "runs": [ { "text": "아티스트" } ] },
            "onTap": { "browseEndpoint": { "browseId": "UC1",
              "browseEndpointContextSupportedConfigs": { "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ARTIST" } } } },
            "buttons": [
              { "buttonRenderer": { "text": { "runs": [ { "text": "셔플" } ] }, "icon": { "iconType": "MUSIC_SHUFFLE" },
                "command": { "watchPlaylistEndpoint": { "playlistId": "RDAO1", "params": "wAEB8gECGAE%3D" } } } },
              { "buttonRenderer": { "text": { "runs": [ { "text": "믹스" } ] }, "icon": { "iconType": "MIX" },
                "command": { "watchPlaylistEndpoint": { "playlistId": "RDEM1", "params": "wAEB" } } } }
            ] } } ] } } } } ] } } }
        """;

        var page = BrowseFeedParser.Parse(json);

        var top = Assert.Single(page.Sections, static s => s.IsTopResult);
        Assert.Equal(2, top.CardActions.Count);
        Assert.Equal("셔플", top.CardActions[0].Label);
        Assert.Equal("RDAO1", top.CardActions[0].PlaylistId);
        Assert.Equal("MIX", top.CardActions[1].IconType);
        Assert.Equal("wAEB", top.CardActions[1].Params);
    }

    [Fact]
    public void Explore_MoodShelfReadsStripeColorsAndRowsPerColumn()
    {
        const string json = """
        { "contents": { "singleColumnBrowseResultsRenderer": { "tabs": [ { "tabRenderer": { "content": { "sectionListRenderer": { "contents": [
          { "musicCarouselShelfRenderer": {
            "header": { "musicCarouselShelfBasicHeaderRenderer": { "title": { "runs": [ { "text": "분위기 및 장르" } ] } } },
            "numItemsPerColumn": "4",
            "contents": [
              { "musicNavigationButtonRenderer": { "buttonText": { "runs": [ { "text": "집중할 때" } ] },
                "solid": { "leftStripeColor": 4291611852 },
                "clickCommand": { "browseEndpoint": { "browseId": "FEmusic_moods_and_genres_category", "params": "P1" } } } },
              { "musicNavigationButtonRenderer": { "buttonText": { "runs": [ { "text": "색 없음" } ] },
                "clickCommand": { "browseEndpoint": { "browseId": "FEmusic_moods_and_genres_category", "params": "P2" } } } }
            ] } }
        ] } } } } ] } } }
        """;

        var section = Assert.Single(BrowseFeedParser.Parse(json).Sections);

        Assert.Equal(Boombox.Core.Models.BrowseSectionLayout.CategoryGrid, section.Layout);
        Assert.Equal(4, section.ItemsPerColumn);
        Assert.Equal(0xFFCCCCCCu, section.Items[0].StripeColor);
        Assert.Null(section.Items[1].StripeColor);
    }

    [Fact]
    public void MoodsPage_GridsKeepTitlesAndWrap()
    {
        const string json = """
        { "contents": { "singleColumnBrowseResultsRenderer": { "tabs": [ { "tabRenderer": { "content": { "sectionListRenderer": { "contents": [
          { "gridRenderer": { "header": { "gridHeaderRenderer": { "title": { "runs": [ { "text": "장르" } ] } } }, "items": [
            { "musicNavigationButtonRenderer": { "buttonText": { "runs": [ { "text": "재즈" } ] },
              "solid": { "leftStripeColor": 4289382399 },
              "clickCommand": { "browseEndpoint": { "browseId": "FEmusic_moods_and_genres_category", "params": "P1" } } } }
          ] } }
        ] } } } } ] } } }
        """;

        var section = Assert.Single(BrowseFeedParser.Parse(json).Sections);

        Assert.Equal("장르", section.Title);
        Assert.Equal(Boombox.Core.Models.BrowseSectionLayout.CategoryGrid, section.Layout);
        Assert.Null(section.ItemsPerColumn);
        Assert.Equal(4289382399u, section.Items[0].StripeColor);
    }
}
