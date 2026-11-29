using System.Text.Json;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsing;

namespace Boombox.InnerTube.Parsers;

/// <summary>
/// Parses shelf-based InnerTube feeds: FEmusic_home, FEmusic_explore, FEmusic_charts,
/// FEmusic_new_releases, FEmusic_moods_and_genres, FEmusic_history, and unified /search.
/// Supports both legacy continuations[] and modern continuationItemRenderer pagination.
/// </summary>
public static class BrowseFeedParser
{
    public static BrowseFeedPage Parse(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new BrowseFeedPage([], []);
        }

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        var chips = RendererParsers.ParseMoodChips(root);
        var sections = new List<BrowseSection>();
        string? continuation = null;

        // Primary path: singleColumnBrowseResultsRenderer or tabbedSearchResultsRenderer
        if (TryFindSectionList(root, out var sectionList))
        {
            ParseSectionList(sectionList, sections, ref continuation);
        }
        else if (root.TryNavigate(out var contSectionList, "continuationContents", "sectionListContinuation"))
        {
            ParseSectionList(contSectionList, sections, ref continuation);
        }
        else if (root.TryGetProperty("onResponseReceivedActions", out var actions) &&
                 actions.ValueKind == JsonValueKind.Array)
        {
            foreach (var action in actions.EnumerateArray())
            {
                if (action.TryNavigate(out var items, "appendContinuationItemsAction", "continuationItems") &&
                    items.ValueKind == JsonValueKind.Array)
                {
                    ParseSectionArray(items, sections, ref continuation);
                }
            }
        }

        return new BrowseFeedPage(sections, chips, continuation);
    }

    private static bool TryFindSectionList(JsonElement root, out JsonElement sectionList)
    {
        if (root.TryNavigate(out var tabs, "contents", "singleColumnBrowseResultsRenderer", "tabs") &&
            tabs.ValueKind == JsonValueKind.Array)
        {
            foreach (var tab in tabs.EnumerateArray())
            {
                if (tab.TryNavigate(out sectionList, "tabRenderer", "content", "sectionListRenderer"))
                {
                    return true;
                }
            }
        }

        if (root.TryNavigate(out var searchTabs, "contents", "tabbedSearchResultsRenderer", "tabs") &&
            searchTabs.ValueKind == JsonValueKind.Array)
        {
            foreach (var tab in searchTabs.EnumerateArray())
            {
                if (tab.TryNavigate(out sectionList, "tabRenderer", "content", "sectionListRenderer"))
                {
                    return true;
                }
            }
        }

        sectionList = default;
        return false;
    }

    private static void ParseSectionList(JsonElement sectionList, List<BrowseSection> sections, ref string? continuation)
    {
        continuation ??= sectionList.ExtractContinuationToken();

        if (sectionList.TryGetProperty("contents", out var contents) && contents.ValueKind == JsonValueKind.Array)
        {
            ParseSectionArray(contents, sections, ref continuation);
        }
    }

    private static void ParseSectionArray(JsonElement contents, List<BrowseSection> sections, ref string? continuation)
    {
        foreach (var entry in contents.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var itemCont = JsonElementExtensions.TryExtractContinuationFromItem(entry);
            if (!string.IsNullOrWhiteSpace(itemCont))
            {
                continuation ??= itemCont;
                continue;
            }

            if (entry.TryGetProperty("musicCarouselShelfRenderer", out var carousel))
            {
                var section = ParseCarouselShelf(carousel);
                if (section is not null)
                {
                    sections.Add(section);
                }
            }
            else if (entry.TryGetProperty("musicShelfRenderer", out var shelf))
            {
                var section = ParseMusicShelf(shelf, ref continuation);
                if (section is not null)
                {
                    sections.Add(section);
                }
            }
            else if (entry.TryGetProperty("gridRenderer", out var grid))
            {
                var section = ParseGridRenderer(grid);
                if (section is not null)
                {
                    sections.Add(section);
                }
            }
            else if (entry.TryGetProperty("musicCardShelfRenderer", out var cardShelf))
            {
                var section = ParseCardShelf(cardShelf);
                if (section is not null)
                {
                    sections.Add(section);
                }
            }
        }
    }

    public static BrowseSection? ParseCarouselShelf(JsonElement carousel)
    {
        string title = string.Empty;
        string? strapline = null;
        string? moreBrowseId = null;
        string? moreParams = null;

        if (carousel.TryNavigate(out var header, "header", "musicCarouselShelfBasicHeaderRenderer"))
        {
            title = header.TryGetProperty("title", out var t) ? (t.GetRunsText() ?? string.Empty) : string.Empty;
            strapline = header.TryGetProperty("strapline", out var st) ? st.GetRunsText() : null;
            if (header.TryNavigate(out var moreEndpoint, "moreContentButton", "buttonRenderer", "navigationEndpoint", "browseEndpoint"))
            {
                moreBrowseId = moreEndpoint.GetStringOrNull("browseId");
                moreParams = moreEndpoint.GetStringOrNull("params");
            }
        }

        var items = new List<BrowseItem>();
        var responsiveCount = 0;
        var twoRowCount = 0;
        var navBtnCount = 0;

        if (carousel.TryGetProperty("contents", out var contents) && contents.ValueKind == JsonValueKind.Array)
        {
            foreach (var elem in contents.EnumerateArray())
            {
                BrowseItem? parsed = null;
                if (elem.TryGetProperty("musicTwoRowItemRenderer", out var twoRow))
                {
                    parsed = RendererParsers.ParseTwoRowItem(twoRow);
                    if (parsed is not null) twoRowCount++;
                }
                else if (elem.TryGetProperty("musicResponsiveListItemRenderer", out var listRow))
                {
                    parsed = RendererParsers.ParseResponsiveBrowseItem(listRow);
                    if (parsed is not null) responsiveCount++;
                }
                else if (elem.TryGetProperty("musicNavigationButtonRenderer", out var navBtn))
                {
                    parsed = RendererParsers.ParseNavigationButton(navBtn);
                    if (parsed is not null) navBtnCount++;
                }

                if (parsed is not null)
                {
                    items.Add(parsed);
                }
            }
        }

        if (items.Count == 0)
        {
            return null;
        }

        BrowseSectionLayout layout;
        if (navBtnCount > 0 && navBtnCount >= responsiveCount && navBtnCount >= twoRowCount)
        {
            layout = BrowseSectionLayout.CategoryGrid;
        }
        else if (responsiveCount > twoRowCount)
        {
            layout = BrowseSectionLayout.TrackList;
        }
        else
        {
            layout = BrowseSectionLayout.Carousel;
        }

        return new BrowseSection(title, items, moreBrowseId, moreParams, layout, strapline);
    }

    public static BrowseSection? ParseMusicShelf(JsonElement shelf, ref string? continuation)
    {
        var title = shelf.TryGetProperty("title", out var t) ? (t.GetRunsText() ?? string.Empty) : string.Empty;
        string? moreBrowseId = null;
        string? moreParams = null;

        if (shelf.TryNavigate(out var bottomEndpoint, "bottomEndpoint", "browseEndpoint"))
        {
            moreBrowseId = bottomEndpoint.GetStringOrNull("browseId");
            moreParams = bottomEndpoint.GetStringOrNull("params");
        }

        // A shelf's own continuation pages that shelf (musicShelfContinuation), not the feed.
        // Promoting it to the page continuation made "load more" request a shelf page that this
        // parser can't read, so it is deliberately not used here.
        var items = new List<BrowseItem>();
        if (shelf.TryGetProperty("contents", out var contents) && contents.ValueKind == JsonValueKind.Array)
        {
            foreach (var elem in contents.EnumerateArray())
            {
                if (!string.IsNullOrWhiteSpace(JsonElementExtensions.TryExtractContinuationFromItem(elem)))
                {
                    continue;
                }

                if (elem.TryGetProperty("musicResponsiveListItemRenderer", out var listRow))
                {
                    var parsed = RendererParsers.ParseResponsiveBrowseItem(listRow);
                    if (parsed is not null)
                    {
                        items.Add(parsed);
                    }
                }
            }
        }

        return items.Count > 0
            ? new BrowseSection(title, items, moreBrowseId, moreParams, BrowseSectionLayout.TrackList)
            : null;
    }

    private static BrowseSection? ParseGridRenderer(JsonElement grid)
    {
        var title = grid.TryNavigate(out var headerTitle, "header", "gridHeaderRenderer", "title")
            ? (headerTitle.GetRunsText() ?? string.Empty)
            : string.Empty;

        var items = new List<BrowseItem>();
        var navBtnCount = 0;
        if (grid.TryGetProperty("items", out var gridItems) && gridItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var elem in gridItems.EnumerateArray())
            {
                BrowseItem? parsed = null;
                if (elem.TryGetProperty("musicTwoRowItemRenderer", out var twoRow))
                {
                    parsed = RendererParsers.ParseTwoRowItem(twoRow);
                }
                else if (elem.TryGetProperty("musicNavigationButtonRenderer", out var navBtn))
                {
                    parsed = RendererParsers.ParseNavigationButton(navBtn);
                    if (parsed is not null) navBtnCount++;
                }

                if (parsed is not null)
                {
                    items.Add(parsed);
                }
            }
        }

        var layout = navBtnCount > 0 && navBtnCount == items.Count
            ? BrowseSectionLayout.CategoryGrid
            : BrowseSectionLayout.Carousel;
        return items.Count > 0 ? new BrowseSection(title, items, Layout: layout) : null;
    }

    private static BrowseSection? ParseCardShelf(JsonElement cardShelf)
    {
        var sectionTitle = cardShelf.TryNavigate(out var hTitle, "header", "musicCardShelfHeaderBasicRenderer", "title")
            ? (hTitle.GetRunsText() ?? "상위 결과")
            : "상위 결과";

        var items = new List<BrowseItem>();

        var mainTitle = cardShelf.TryGetProperty("title", out var t) ? t.GetRunsText() : null;
        var subtitle = cardShelf.TryGetProperty("subtitle", out var s) ? s.GetRunsText() : null;
        var thumbUrl = cardShelf.TryGetProperty("thumbnail", out var th)
            ? JsonElementExtensions.NormalizeThumbnailUrl(th.ExtractBestThumbnailUrl(), 256)
            : null;

        if (!string.IsNullOrWhiteSpace(mainTitle))
        {
            if (cardShelf.TryNavigate(out var watchEp, "onTap", "watchEndpoint") &&
                watchEp.GetStringOrNull("videoId") is { Length: > 0 } videoId)
            {
                var artists = new List<ArtistRef>();
                AlbumRef? album = null;
                var duration = TimeSpan.Zero;
                if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
                {
                    RendererParsers.ParseMetadataRuns(runs, artists, ref album, ref duration);
                }

                var track = new Track(videoId, mainTitle, artists, album, duration, thumbUrl);
                items.Add(new BrowseItem(BrowseItemKind.Track, mainTitle, subtitle, thumbUrl, Track: track));
            }
            else if (cardShelf.TryNavigate(out var browseEp, "onTap", "browseEndpoint") &&
                     browseEp.GetStringOrNull("browseId") is { Length: > 0 } browseId)
            {
                var pageType = browseEp.TryNavigate(
                    out var pt,
                    "browseEndpointContextSupportedConfigs",
                    "browseEndpointContextMusicConfig",
                    "pageType")
                    ? pt.AsStringOrNull()
                    : null;
                var kind = RendererParsers.ClassifyBrowseKind(browseId, pageType);
                items.Add(new BrowseItem(kind, mainTitle, subtitle, thumbUrl, browseId));
            }
        }

        if (cardShelf.TryGetProperty("contents", out var contents) && contents.ValueKind == JsonValueKind.Array)
        {
            foreach (var elem in contents.EnumerateArray())
            {
                if (elem.TryGetProperty("musicResponsiveListItemRenderer", out var row))
                {
                    var parsed = RendererParsers.ParseResponsiveBrowseItem(row);
                    if (parsed is not null)
                    {
                        items.Add(parsed);
                    }
                }
            }
        }

        return items.Count > 0 ? new BrowseSection(sectionTitle, items) : null;
    }
}
