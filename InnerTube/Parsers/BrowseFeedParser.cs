using System.Text.Json;
using Boombox.Core;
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
    /// <param name="shelfContinuationIsPage">
    /// True for pages whose results are one paged shelf (filtered search, "more" lists): the
    /// shelf's continuation is then the page continuation. On feeds with several preview shelves
    /// (home) a shelf continuation only pages that shelf and must not be used for "load more".
    /// </param>
    public static BrowseFeedPage Parse(string rawJson, bool shelfContinuationIsPage = false)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new BrowseFeedPage([], []);
        }

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        var page = new PageAccumulator(shelfContinuationIsPage);
        var chips = RendererParsers.ParseMoodChips(root);

        if (TryFindSectionList(root, out var sectionList))
        {
            ParseSectionList(sectionList, page);
        }
        else if (root.TryNavigate(out var contSectionList, "continuationContents", "sectionListContinuation"))
        {
            ParseSectionList(contSectionList, page);
        }
        else if (root.TryNavigate(out var shelfContinuation, "continuationContents", "musicShelfContinuation"))
        {
            // Next page of a single shelf (filtered search, "more" lists): its continuation is the page's.
            AddSection(page, ParseMusicShelf(shelfContinuation, ref page.Continuation));
            page.Continuation ??= shelfContinuation.ExtractContinuationToken();
        }
        else if (root.TryNavigate(out var gridContinuation, "continuationContents", "gridContinuation"))
        {
            AddSection(page, ParseGridRenderer(gridContinuation));
            page.Continuation ??= gridContinuation.ExtractContinuationToken();
        }
        else if (root.TryGetProperty("onResponseReceivedActions", out var actions) &&
                 actions.ValueKind == JsonValueKind.Array)
        {
            foreach (var action in actions.EnumerateArray())
            {
                if (action.TryNavigate(out var items, "appendContinuationItemsAction", "continuationItems") &&
                    items.ValueKind == JsonValueKind.Array)
                {
                    ParseSectionArray(items, page);

                    // Next page of a single grid: the cards come without a gridRenderer around them.
                    AddSection(page, ParseGridItems(string.Empty, items));
                }
            }
        }

        // Only a grid that is the whole page ("more" pages) fills it with rows of cards. Grids on
        // a page with other sections, such as a mood's playlists, stay one shelf each.
        if (page.Sections.Count > 1)
        {
            for (var i = 0; i < page.Sections.Count; i++)
            {
                if (page.Sections[i].Layout == BrowseSectionLayout.CardGrid)
                {
                    page.Sections[i] = page.Sections[i] with { Layout = BrowseSectionLayout.Carousel };
                }
            }
        }

        // A page that is a single shelf/grid (category "more" lists, chart sub pages) is paged by
        // that shelf's continuation.
        if (page.Continuation is null && page.ShelfCount == 1)
        {
            page.Continuation = page.SingleShelfContinuation;
        }

        var (countries, selectedCountry) = ParseCountryOptions(root);
        return new BrowseFeedPage(page.Sections, chips, page.Continuation)
        {
            Correction = page.Correction,
            Notice = page.Notice,
            CountryOptions = countries,
            SelectedCountry = selectedCountry,
            SearchTabs = ParseSearchTabs(root),
            SortOptions = RendererParsers.ParseSortFilterButton(root)
        };
    }

    /// <summary>tabbedSearchResultsRenderer.tabs: title, selected, endpoint.searchEndpoint.params.</summary>
    private static IReadOnlyList<SearchSourceTab> ParseSearchTabs(JsonElement root)
    {
        if (!root.TryNavigate(out var tabs, "contents", "tabbedSearchResultsRenderer", "tabs") ||
            tabs.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<SearchSourceTab>();
        foreach (var tab in tabs.EnumerateArray())
        {
            if (!tab.TryGetProperty("tabRenderer", out var renderer))
            {
                continue;
            }

            var title = renderer.GetStringOrNull("title");
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var tabParams = renderer.TryNavigate(out var p, "endpoint", "searchEndpoint", "params") ? p.AsStringOrNull() : null;
            result.Add(new SearchSourceTab(title, tabParams, renderer.GetBoolOrNull("selected") == true));
        }

        return result.Count > 1 ? result : [];
    }

    /// <summary>
    /// Chart country choices live in frameworkUpdates as musicFormBooleanChoice entities
    /// (opaqueToken = country code, selected flag).
    /// </summary>
    private static (IReadOnlyList<string> Codes, string? Selected) ParseCountryOptions(JsonElement root)
    {
        if (!root.TryNavigate(out var mutations, "frameworkUpdates", "entityBatchUpdate", "mutations") ||
            mutations.ValueKind != JsonValueKind.Array)
        {
            return ([], null);
        }

        var codes = new List<string>();
        string? selected = null;
        foreach (var mutation in mutations.EnumerateArray())
        {
            if (!mutation.TryNavigate(out var choice, "payload", "musicFormBooleanChoice"))
            {
                continue;
            }

            var code = choice.GetStringOrNull("opaqueToken");
            if (code is not { Length: 2 } || codes.Contains(code))
            {
                continue;
            }

            codes.Add(code);
            if (choice.GetBoolOrNull("selected") == true)
            {
                selected = code;
            }
        }

        return (codes, selected);
    }

    /// <summary>Mutable state while walking one response.</summary>
    private sealed class PageAccumulator(bool shelfContinuationIsPage)
    {
        public readonly List<BrowseSection> Sections = [];
        public readonly List<BrowseItem> LooseRows = [];
        public readonly bool ShelfContinuationIsPage = shelfContinuationIsPage;
        public string? Continuation;
        public SearchCorrection? Correction;
        public string? Notice;
        public int ShelfCount;
        public string? SingleShelfContinuation;
    }

    private static void AddSection(PageAccumulator page, BrowseSection? section)
    {
        if (section is not null)
        {
            page.Sections.Add(section);
        }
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
            // Library searches return both tabs, the unselected catalog one as an empty shell:
            // read the selected tab, falling back to the first one with content.
            foreach (var tab in searchTabs.EnumerateArray())
            {
                if (tab.TryNavigate(out var renderer, "tabRenderer") &&
                    renderer.GetBoolOrNull("selected") == true &&
                    renderer.TryNavigate(out sectionList, "content", "sectionListRenderer"))
                {
                    return true;
                }
            }

            foreach (var tab in searchTabs.EnumerateArray())
            {
                if (tab.TryNavigate(out sectionList, "tabRenderer", "content", "sectionListRenderer"))
                {
                    return true;
                }
            }
        }

        // Some browse ids (e.g. the /next "related" tab, MPTRt_...) return the section list directly.
        if (root.TryNavigate(out sectionList, "contents", "sectionListRenderer"))
        {
            return true;
        }

        sectionList = default;
        return false;
    }

    private static void ParseSectionList(JsonElement sectionList, PageAccumulator page)
    {
        page.Continuation ??= sectionList.ExtractContinuationToken();

        if (sectionList.TryGetProperty("contents", out var contents) && contents.ValueKind == JsonValueKind.Array)
        {
            ParseSectionArray(contents, page);
        }
    }

    private static void ParseSectionArray(JsonElement contents, PageAccumulator page)
    {
        foreach (var entry in contents.EnumerateArray())
        {
            ParseSectionEntry(entry, page);
        }
    }

    private static void ParseSectionEntry(JsonElement entry, PageAccumulator page)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var itemCont = JsonElementExtensions.TryExtractContinuationFromItem(entry);
        if (!string.IsNullOrWhiteSpace(itemCont))
        {
            page.Continuation ??= itemCont;
            return;
        }

        if (entry.TryGetProperty("musicCarouselShelfRenderer", out var carousel))
        {
            AddSection(page, ParseCarouselShelf(carousel));
            page.ShelfCount++;
        }
        else if (entry.TryGetProperty("musicShelfRenderer", out var shelf))
        {
            string? shelfContinuation = null;
            AddSection(page, ParseMusicShelf(shelf, ref shelfContinuation));
            shelfContinuation ??= shelf.ExtractContinuationToken();
            page.ShelfCount++;
            page.SingleShelfContinuation = shelfContinuation;
            if (page.ShelfContinuationIsPage)
            {
                page.Continuation ??= shelfContinuation;
            }
        }
        else if (entry.TryGetProperty("gridRenderer", out var grid))
        {
            AddSection(page, ParseGridRenderer(grid));
            page.ShelfCount++;
            page.SingleShelfContinuation = grid.ExtractContinuationToken();
            if (page.ShelfContinuationIsPage)
            {
                page.Continuation ??= page.SingleShelfContinuation;
            }
        }
        else if (entry.TryGetProperty("musicCardShelfRenderer", out var cardShelf))
        {
            AddSection(page, ParseCardShelf(cardShelf));
        }
        else if (entry.TryGetProperty("itemSectionRenderer", out var itemSection))
        {
            ParseItemSection(itemSection, page);
        }
    }

    /// <summary>
    /// itemSectionRenderer wraps loose result rows (unified search), spelling corrections,
    /// notices and sometimes nested shelves.
    /// </summary>
    private static void ParseItemSection(JsonElement itemSection, PageAccumulator page)
    {
        if (!itemSection.TryGetProperty("contents", out var contents) || contents.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var rows = new List<BrowseItem>();
        foreach (var entry in contents.EnumerateArray())
        {
            if (entry.TryGetProperty("musicResponsiveListItemRenderer", out var row))
            {
                if (RendererParsers.ParseResponsiveBrowseItem(row) is { } item)
                {
                    rows.Add(item);
                }
            }
            else if (entry.TryGetProperty("showingResultsForRenderer", out var showing))
            {
                page.Correction ??= ParseCorrection(showing, autoCorrected: true);
            }
            else if (entry.TryGetProperty("didYouMeanRenderer", out var didYouMean))
            {
                page.Correction ??= ParseCorrection(didYouMean, autoCorrected: false);
            }
            else if (entry.TryGetProperty("messageRenderer", out var message))
            {
                page.Notice ??= message.TryGetProperty("text", out var text) ? text.GetRunsText() : null;
            }
            else
            {
                // Nested shelves (rare) are parsed like top-level ones.
                ParseSectionEntry(entry, page);
            }
        }

        if (rows.Count == 0)
        {
            return;
        }

        // Unified search wraps every loose result in its own itemSectionRenderer. Collect them all
        // in one section, where the first one was, instead of an untitled section for each.
        if (page.LooseRows.Count == 0)
        {
            page.Sections.Add(new BrowseSection(string.Empty, page.LooseRows, Layout: BrowseSectionLayout.TrackList)
            {
                IsLooseRows = true
            });
        }

        page.LooseRows.AddRange(rows);
    }

    private static SearchCorrection? ParseCorrection(JsonElement renderer, bool autoCorrected)
    {
        var corrected = renderer.TryGetProperty("correctedQuery", out var cq) ? cq.GetRunsText() : null;
        var correctedQuery = renderer.TryNavigate(out var endpoint, "correctedQueryEndpoint", "searchEndpoint", "query")
            ? endpoint.AsStringOrNull()
            : corrected;
        var original = renderer.TryGetProperty("originalQuery", out var oq) ? oq.GetRunsText() : null;
        var originalQuery = renderer.TryNavigate(out var originalEndpoint, "originalQueryEndpoint", "searchEndpoint", "query")
            ? originalEndpoint.AsStringOrNull()
            : original;

        return string.IsNullOrWhiteSpace(correctedQuery)
            ? null
            : new SearchCorrection(correctedQuery, originalQuery, autoCorrected);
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

        return new BrowseSection(title, items, moreBrowseId, moreParams, layout, strapline)
        {
            ItemsPerColumn = ReadItemsPerColumn(carousel)
        };
    }

    // numItemsPerColumn is a string ("4"); accept a number too. Absent means a single row.
    private static int ReadItemsPerColumn(JsonElement carousel)
    {
        if (!carousel.TryGetProperty("numItemsPerColumn", out var value))
        {
            return 1;
        }

        var parsed = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out var number) => number,
            _ => 1
        };

        return Math.Clamp(parsed, 1, 8);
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

        // Unified search shelves link "모두 보기" to the same query with a filter.
        var moreSearchParams = shelf.TryNavigate(out var searchEndpoint, "bottomEndpoint", "searchEndpoint")
            ? searchEndpoint.GetStringOrNull("params")
            : null;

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
            {
                MoreSearchParams = moreSearchParams,
                ReloadContinuation = shelf.TryGetProperty("continuations", out var shelfContinuations)
                    ? RendererParsers.FindReloadContinuation(shelfContinuations)
                    : null
            }
            : null;
    }

    private static BrowseSection? ParseGridRenderer(JsonElement grid)
    {
        var title = grid.TryNavigate(out var headerTitle, "header", "gridHeaderRenderer", "title")
            ? (headerTitle.GetRunsText() ?? string.Empty)
            : string.Empty;

        return grid.TryGetProperty("items", out var gridItems) ? ParseGridItems(title, gridItems) : null;
    }

    private static BrowseSection? ParseGridItems(string title, JsonElement gridItems)
    {
        var items = new List<BrowseItem>();
        var navBtnCount = 0;
        if (gridItems.ValueKind == JsonValueKind.Array)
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
            : BrowseSectionLayout.CardGrid;
        return items.Count > 0 ? new BrowseSection(title, items, Layout: layout) : null;
    }

    private static BrowseSection? ParseCardShelf(JsonElement cardShelf)
    {
        var sectionTitle = cardShelf.TryNavigate(out var hTitle, "header", "musicCardShelfHeaderBasicRenderer", "title")
            ? (hTitle.GetRunsText() ?? Loc.Get("Search_TopResult"))
            : Loc.Get("Search_TopResult");

        var items = new List<BrowseItem>();

        var mainTitle = cardShelf.TryGetProperty("title", out var t) ? t.GetRunsText() : null;
        var subtitle = cardShelf.TryGetProperty("subtitle", out var s) ? s.GetRunsText() : null;
        // Linked, so the top card can show the type as a badge and keep artist / album links.
        var subtitleRuns = s.ValueKind == JsonValueKind.Object ? RendererParsers.ParseTextLinks(s) : null;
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

                var track = new Track(videoId, mainTitle, artists, album, duration, thumbUrl)
                {
                    MusicVideoType = RendererParsers.ReadMusicVideoType(watchEp)
                };
                items.Add(new BrowseItem(BrowseItemKind.Track, mainTitle, subtitle, thumbUrl, Track: track, SubtitleRuns: subtitleRuns));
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
                items.Add(new BrowseItem(kind, mainTitle, subtitle, thumbUrl, browseId, SubtitleRuns: subtitleRuns));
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

        return items.Count > 0
            ? new BrowseSection(sectionTitle, items) { IsTopResult = true, CardActions = ParseCardActions(cardShelf) }
            : null;
    }

    private static IReadOnlyList<CardAction> ParseCardActions(JsonElement cardShelf)
    {
        if (!cardShelf.TryGetProperty("buttons", out var buttons) || buttons.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var actions = new List<CardAction>();
        foreach (var entry in buttons.EnumerateArray())
        {
            if (!entry.TryGetProperty("buttonRenderer", out var button) ||
                !button.TryGetProperty("text", out var textEl) ||
                textEl.GetRunsText() is not { Length: > 0 } label)
            {
                continue;
            }

            JsonElement endpoint = default;
            var found = false;
            foreach (var holder in new[] { "command", "navigationEndpoint" })
            {
                if (button.TryGetProperty(holder, out var cmd) &&
                    (cmd.TryGetProperty("watchPlaylistEndpoint", out endpoint) || cmd.TryGetProperty("watchEndpoint", out endpoint)))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                continue;
            }

            var icon = button.TryNavigate(out var iconEl, "icon", "iconType") ? iconEl.AsStringOrNull() : null;
            actions.Add(new CardAction(
                label.Trim(),
                endpoint.GetStringOrNull("playlistId"),
                endpoint.GetStringOrNull("videoId"),
                endpoint.GetStringOrNull("params"),
                icon));
        }

        return actions;
    }
}
