using System.Text.Json;
using Boombox.Core;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsing;

namespace Boombox.InnerTube.Parsers;

/// <summary>
/// Parses Library endpoints (FEmusic_liked_playlists, FEmusic_liked_albums, FEmusic_library_corpus_track_artists)
/// and Detail pages (Album MPREb_..., Playlist VL..., Liked Songs VLLM, Artist UC...).
/// </summary>
public static class LibraryAndDetailParsers
{
    public static IReadOnlyList<PlaylistSummary> ParseLibraryPlaylists(string rawJson)
    {
        var results = new List<PlaylistSummary>();
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return results;
        }

        using var doc = JsonDocument.Parse(rawJson);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        CollectPlaylistTwoRowItems(doc.RootElement, results, seen);
        return results;
    }

    public static IReadOnlyList<BrowseItem> ParseLibraryAlbums(string rawJson)
    {
        var page = BrowseFeedParser.Parse(rawJson);
        return page.Sections
            .SelectMany(static s => s.Items)
            .Where(static i => i.Kind == BrowseItemKind.Album || (i.BrowseId?.StartsWith("MPREb_", StringComparison.Ordinal) ?? false))
            .ToList();
    }

    public static IReadOnlyList<BrowseItem> ParseLibraryArtists(string rawJson)
    {
        var page = BrowseFeedParser.Parse(rawJson);
        return page.Sections
            .SelectMany(static s => s.Items)
            .Where(static i => !string.IsNullOrWhiteSpace(i.BrowseId))
            .Select(static i => i with { Kind = BrowseItemKind.Artist })
            .ToList();
    }

    public static CollectionDetail ParseCollectionDetail(string rawJson, string browseId)
    {
        var isAlbum = browseId.StartsWith("MPREb_", StringComparison.Ordinal);
        var isLikedSongs = string.Equals(browseId, "VLLM", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(browseId, "LM", StringComparison.OrdinalIgnoreCase);

        string title = isLikedSongs ? Loc.Get("Common_LikedMusic") : string.Empty;
        string? subtitle = null;
        string? description = null;
        string? thumbUrl = null;
        string? authorName = null;
        string? authorBrowseId = null;
        string? yearText = null;
        string? serverStats = null;
        string? playlistId = browseId.StartsWith("VL", StringComparison.Ordinal) ? browseId[2..] : null;
        var isOwned = false;
        var tracks = new List<Track>();
        string? continuation = null;

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new CollectionDetail(
                browseId, playlistId, title, subtitle, description, thumbUrl,
                authorName, authorBrowseId, yearText, isAlbum, isOwned, isLikedSongs, tracks, continuation);
        }

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        // Parse header (desktop twoColumnBrowseResultsRenderer OR legacy header.musicDetailHeaderRenderer)
        if (TryFindResponsiveOrEditableHeader(root, out var headerObj, out var editableFound))
        {
            isOwned = editableFound && !isLikedSongs;
            ParseHeaderObject(
                headerObj,
                ref title,
                ref subtitle,
                ref description,
                ref thumbUrl,
                ref authorName,
                ref authorBrowseId,
                ref yearText,
                ref serverStats,
                ref playlistId);
        }
        else if (root.TryNavigate(out var legacyHeader, "header", "musicDetailHeaderRenderer"))
        {
            ParseHeaderObject(
                legacyHeader,
                ref title,
                ref subtitle,
                ref description,
                ref thumbUrl,
                ref authorName,
                ref authorBrowseId,
                ref yearText,
                ref serverStats,
                ref playlistId);
        }

        var fallbackAlbum = isAlbum && !string.IsNullOrWhiteSpace(title)
            ? new AlbumRef(title, browseId)
            : null;
        var normalizedThumb = JsonElementExtensions.NormalizeThumbnailUrl(thumbUrl, 256);

        // Extract tracks from primary/secondary shelves or continuation payloads
        var skippedItems = 0;
        CollectCollectionTracks(root, tracks, fallbackAlbum, normalizedThumb, isLikedSongs, ref continuation, ref skippedItems);

        // For album tracks that omit per-row artist runs, fill from album author
        if (isAlbum && !string.IsNullOrWhiteSpace(authorName))
        {
            for (var i = 0; i < tracks.Count; i++)
            {
                if (tracks[i].Artists.Count == 0)
                {
                    tracks[i] = tracks[i] with
                    {
                        Artists = new[] { new ArtistRef(authorName, authorBrowseId) }
                    };
                }
            }
        }

        return new CollectionDetail(
            BrowseId: browseId,
            PlaylistId: playlistId,
            Title: string.IsNullOrWhiteSpace(title) ? (isAlbum ? Loc.Get("Common_Album") : Loc.Get("Common_Playlist")) : title,
            Subtitle: subtitle,
            Description: description,
            ThumbnailUrl: JsonElementExtensions.NormalizeThumbnailUrl(thumbUrl, 544),
            AuthorName: authorName,
            AuthorBrowseId: authorBrowseId,
            YearText: yearText,
            IsAlbum: isAlbum,
            IsOwned: isOwned,
            IsLikedSongs: isLikedSongs,
            Tracks: tracks,
            ContinuationToken: continuation)
        {
            SkippedItemCount = skippedItems,
            ServerStats = serverStats,
            LibraryToggle = FindLibraryToggle(root),
            PrivacyStatus = FindPrivacy(root),
            IsExplicit = HasExplicitHeaderBadge(root),
            RelatedSections = CollectRelatedSections(root),
            FilterChips = RendererParsers.ParseReloadChips(root),
            SuggestionsContinuation = root.TryNavigate(out var secondaryList, "contents", "twoColumnBrowseResultsRenderer", "secondaryContents", "sectionListRenderer")
                ? secondaryList.ExtractContinuationToken()
                : null,
            SortOptions = RendererParsers.ParsePlaylistSortMenu(root)
        };
    }

    public static ArtistDetail ParseArtistDetail(string rawJson, string browseId)
    {
        var name = Loc.Get("Common_Artist");
        string? description = null;
        string? bannerUrl = null;
        string? subscriberCount = null;
        var isSubscribed = false;
        string? subscribeParams = null;
        string? shufflePlaylistId = null;
        string? radioPlaylistId = null;
        string? subscribeChannelId = null;
        string? monthlyListeners = null;
        string? shuffleParams = null;
        string? radioParams = null;
        var topSongs = new List<Track>();
        string? topSongsBrowseId = null;
        var sections = new List<BrowseSection>();

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new ArtistDetail(
                browseId, name, description, bannerUrl, subscriberCount, isSubscribed,
                subscribeParams, shufflePlaylistId, radioPlaylistId, topSongs, topSongsBrowseId, sections);
        }

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        if (root.TryGetProperty("header", out var headerObj) && headerObj.ValueKind == JsonValueKind.Object)
        {
            JsonElement artistHeader = default;
            if (headerObj.TryGetProperty("musicImmersiveHeaderRenderer", out var immersive))
            {
                artistHeader = immersive;
            }
            else if (headerObj.TryGetProperty("musicVisualHeaderRenderer", out var visual))
            {
                artistHeader = visual;
            }

            if (artistHeader.ValueKind == JsonValueKind.Object)
            {
                name = artistHeader.TryGetProperty("title", out var t) ? (t.GetRunsText() ?? name) : name;
                description = artistHeader.TryGetProperty("description", out var d) ? d.GetRunsText() : null;
                if (artistHeader.TryGetProperty("thumbnail", out var th))
                {
                    bannerUrl = JsonElementExtensions.NormalizeThumbnailUrl(th.ExtractBestThumbnailUrl(), 544);
                }

                monthlyListeners = artistHeader.TryGetProperty("monthlyListenerCount", out var mlc) ? mlc.GetRunsText() : null;

                if (artistHeader.TryNavigate(out var subBtn, "subscriptionButton", "subscribeButtonRenderer"))
                {
                    isSubscribed = subBtn.GetBoolOrNull("subscribed") ?? false;
                    subscriberCount = FirstRunsText(subBtn, "subscriberCountText", "longSubscriberCountText", "shortSubscriberCountText");
                    subscribeChannelId = subBtn.GetStringOrNull("channelId");

                    // Current responses use serviceEndpoints; onSubscribeEndpoints is the legacy name.
                    foreach (var listName in (ReadOnlySpan<string>)["serviceEndpoints", "onSubscribeEndpoints"])
                    {
                        if (!subBtn.TryGetProperty(listName, out var eps) || eps.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (var ep in eps.EnumerateArray())
                        {
                            if (!ep.TryGetProperty("subscribeEndpoint", out var subscribeEndpoint))
                            {
                                continue;
                            }

                            subscribeParams ??= subscribeEndpoint.GetStringOrNull("params");
                            if (subscribeChannelId is null &&
                                subscribeEndpoint.TryGetProperty("channelIds", out var ids) &&
                                ids.ValueKind == JsonValueKind.Array &&
                                ids.GetArrayLength() > 0)
                            {
                                subscribeChannelId = ids[0].AsStringOrNull();
                            }
                        }
                    }
                }

                (shufflePlaylistId, shuffleParams) = ReadButtonPlaylist(artistHeader, "playButton");
                (radioPlaylistId, radioParams) = ReadButtonPlaylist(artistHeader, "startRadioButton");
            }
        }

        var feed = BrowseFeedParser.Parse(rawJson);
        foreach (var section in feed.Sections)
        {
            if (topSongs.Count == 0 && section.Items.All(static i => i.Kind == BrowseItemKind.Track))
            {
                foreach (var item in section.Items)
                {
                    if (item.Track is not null)
                    {
                        topSongs.Add(item.Track);
                    }
                }

                topSongsBrowseId = section.MoreBrowseId;
            }
            else
            {
                sections.Add(section);
            }
        }

        return new ArtistDetail(
            BrowseId: browseId,
            Name: name,
            Description: description,
            BannerThumbnailUrl: bannerUrl,
            SubscriberCountText: subscriberCount,
            IsSubscribed: isSubscribed,
            SubscribeParams: subscribeParams,
            ShufflePlaylistId: shufflePlaylistId,
            RadioPlaylistId: radioPlaylistId,
            TopSongs: topSongs,
            TopSongsBrowseId: topSongsBrowseId,
            Sections: sections,
            SubscribeChannelId: subscribeChannelId ?? browseId,
            MonthlyListenerCountText: monthlyListeners,
            ShuffleParams: shuffleParams,
            RadioParams: radioParams);
    }

    /// <summary>
    /// The header's save button: a toggleButtonRenderer with a library/bookmark icon. Saving goes
    /// through likeEndpoint (playlistId) or a pair of feedback tokens.
    /// </summary>
    private static CollectionLibraryToggle? FindLibraryToggle(JsonElement root)
    {
        foreach (var toggle in FindAll(root, "toggleButtonRenderer", maxDepth: 30))
        {
            var icon = toggle.TryNavigate(out var i, "defaultIcon", "iconType") ? i.AsStringOrNull() : null;
            if (icon is null || !(icon.Contains("LIBRARY", StringComparison.Ordinal) || icon.Contains("BOOKMARK", StringComparison.Ordinal)))
            {
                continue;
            }

            string? playlistId = null;
            foreach (var endpointName in (ReadOnlySpan<string>)["defaultServiceEndpoint", "toggledServiceEndpoint"])
            {
                if (toggle.TryNavigate(out var pid, endpointName, "likeEndpoint", "target", "playlistId"))
                {
                    playlistId ??= pid.AsStringOrNull();
                }
            }

            var save = toggle.TryNavigate(out var st, "defaultServiceEndpoint", "feedbackEndpoint", "feedbackToken") ? st.AsStringOrNull() : null;
            var remove = toggle.TryNavigate(out var rt, "toggledServiceEndpoint", "feedbackEndpoint", "feedbackToken") ? rt.AsStringOrNull() : null;
            if (playlistId is null && save is null && remove is null)
            {
                continue;
            }

            return new CollectionLibraryToggle(toggle.GetBoolOrNull("isToggled") ?? false, playlistId, save, remove);
        }

        return null;
    }

    private static string? FindPrivacy(JsonElement root)
    {
        foreach (var editHeader in FindAll(root, "musicPlaylistEditHeaderRenderer", maxDepth: 30))
        {
            if (editHeader.GetStringOrNull("privacy") is { Length: > 0 } privacy)
            {
                return privacy;
            }
        }

        return null;
    }

    private static bool HasExplicitHeaderBadge(JsonElement root)
    {
        foreach (var headerName in (ReadOnlySpan<string>)["musicResponsiveHeaderRenderer", "musicDetailHeaderRenderer"])
        {
            foreach (var header in FindAll(root, headerName, maxDepth: 20))
            {
                if (header.GetRawText().Contains("MUSIC_EXPLICIT_BADGE", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Carousels after the track shelf in secondaryContents (album "other versions" etc.).</summary>
    private static IReadOnlyList<BrowseSection> CollectRelatedSections(JsonElement root)
    {
        if (!root.TryNavigate(out var contents, "contents", "twoColumnBrowseResultsRenderer", "secondaryContents", "sectionListRenderer", "contents") ||
            contents.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var sections = new List<BrowseSection>();
        foreach (var entry in contents.EnumerateArray())
        {
            if (entry.TryGetProperty("musicCarouselShelfRenderer", out var carousel) &&
                BrowseFeedParser.ParseCarouselShelf(carousel) is { } section)
            {
                sections.Add(section);
            }
        }

        return sections;
    }

    private static IEnumerable<JsonElement> FindAll(JsonElement element, string propertyName, int maxDepth, int depth = 0)
    {
        if (depth > maxDepth)
        {
            yield break;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals(propertyName) && property.Value.ValueKind == JsonValueKind.Object)
                {
                    yield return property.Value;
                }
                else
                {
                    foreach (var found in FindAll(property.Value, propertyName, maxDepth, depth + 1))
                    {
                        yield return found;
                    }
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                foreach (var found in FindAll(child, propertyName, maxDepth, depth + 1))
                {
                    yield return found;
                }
            }
        }
    }

    private static string? FirstRunsText(JsonElement element, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.GetRunsText() is { Length: > 0 } text)
            {
                return text;
            }
        }

        return null;
    }

    /// <summary>
    /// Playlist id + params of a header button. The radio button now uses watchPlaylistEndpoint;
    /// watchEndpoint is the older shape (and is still used by the play/shuffle button).
    /// </summary>
    private static (string? PlaylistId, string? Params) ReadButtonPlaylist(JsonElement header, string buttonName)
    {
        if (!header.TryNavigate(out var endpoint, buttonName, "buttonRenderer", "navigationEndpoint"))
        {
            return (null, null);
        }

        foreach (var kind in (ReadOnlySpan<string>)["watchPlaylistEndpoint", "watchEndpoint"])
        {
            if (endpoint.TryGetProperty(kind, out var watch) && watch.GetStringOrNull("playlistId") is { Length: > 0 } id)
            {
                return (id, watch.GetStringOrNull("params"));
            }
        }

        return (null, null);
    }

    private static void CollectPlaylistTwoRowItems(
        JsonElement element,
        List<PlaylistSummary> results,
        HashSet<string> seen)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("musicTwoRowItemRenderer", out var twoRow) &&
                twoRow.ValueKind == JsonValueKind.Object)
            {
                var item = RendererParsers.ParseTwoRowItem(twoRow);
                if (item is not null &&
                    !string.IsNullOrWhiteSpace(item.BrowseId) &&
                    (item.BrowseId.StartsWith("VL", StringComparison.Ordinal) || item.Kind == BrowseItemKind.Playlist))
                {
                    var pureId = item.BrowseId.StartsWith("VL", StringComparison.Ordinal)
                        ? item.BrowseId[2..]
                        : (item.PlaylistId ?? item.BrowseId);

                    // Skip "Liked Music" (LM) and "Episodes for Later" (SE) from custom playlists list (LM has dedicated nav item)
                    if (!string.IsNullOrWhiteSpace(pureId) &&
                        !string.Equals(pureId, "LM", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(pureId, "SE", StringComparison.OrdinalIgnoreCase) &&
                        seen.Add(pureId))
                    {
                        // FEmusic_liked_playlists mixes your playlists with saved ones; only yours
                        // offer edit/delete in the card menu.
                        results.Add(new PlaylistSummary(
                            PlaylistId: pureId,
                            Title: item.Title,
                            Subtitle: item.Subtitle,
                            ThumbnailUrl: item.ThumbnailUrl,
                            IsOwned: RendererParsers.HasOwnerMenu(twoRow)));
                    }
                }

                return;
            }

            foreach (var prop in element.EnumerateObject())
            {
                CollectPlaylistTwoRowItems(prop.Value, results, seen);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                CollectPlaylistTwoRowItems(child, results, seen);
            }
        }
    }

    private static bool TryFindResponsiveOrEditableHeader(
        JsonElement root,
        out JsonElement headerObj,
        out bool isEditable)
    {
        isEditable = false;
        if (root.TryNavigate(
                out var primaryContents,
                "contents",
                "twoColumnBrowseResultsRenderer",
                "tabs") &&
            primaryContents.ValueKind == JsonValueKind.Array)
        {
            foreach (var tab in primaryContents.EnumerateArray())
            {
                if (tab.TryNavigate(out var sectionContents, "tabRenderer", "content", "sectionListRenderer", "contents") &&
                    sectionContents.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in sectionContents.EnumerateArray())
                    {
                        if (entry.TryGetProperty("musicEditablePlaylistDetailHeaderRenderer", out var editable))
                        {
                            isEditable = true;
                            if (editable.TryNavigate(out headerObj, "header", "musicResponsiveHeaderRenderer"))
                            {
                                return true;
                            }

                            if (editable.TryNavigate(out headerObj, "header", "musicDetailHeaderRenderer"))
                            {
                                return true;
                            }
                        }

                        if (entry.TryGetProperty("musicResponsiveHeaderRenderer", out headerObj))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        if (root.TryNavigate(out var topEditable, "header", "musicEditablePlaylistDetailHeaderRenderer"))
        {
            isEditable = true;
            if (topEditable.TryNavigate(out headerObj, "header", "musicDetailHeaderRenderer") ||
                topEditable.TryNavigate(out headerObj, "header", "musicResponsiveHeaderRenderer"))
            {
                return true;
            }
        }

        headerObj = default;
        return false;
    }

    private static void ParseHeaderObject(
        JsonElement header,
        ref string title,
        ref string? subtitle,
        ref string? description,
        ref string? thumbUrl,
        ref string? authorName,
        ref string? authorBrowseId,
        ref string? yearText,
        ref string? serverStats,
        ref string? playlistId)
    {
        if (header.TryGetProperty("title", out var t))
        {
            title = t.GetRunsText() ?? title;
        }

        if (header.TryGetProperty("subtitle", out var sub))
        {
            subtitle = sub.GetRunsText();
            if (sub.TryGetProperty("runs", out var subRuns) && subRuns.ValueKind == JsonValueKind.Array)
            {
                foreach (var run in subRuns.EnumerateArray())
                {
                    var text = run.GetStringOrNull("text")?.Trim();
                    if (string.IsNullOrEmpty(text) || text is "•" or "·")
                    {
                        continue;
                    }

                    if (run.TryNavigate(out var be, "navigationEndpoint", "browseEndpoint"))
                    {
                        authorName ??= text;
                        authorBrowseId ??= be.GetStringOrNull("browseId");
                    }
                    else if (text.Length == 4 && int.TryParse(text, out var year) && year is >= 1900 and <= 2100)
                    {
                        yearText ??= text;
                    }
                }
            }
        }

        if (header.TryGetProperty("straplineTextOne", out var strap))
        {
            var strapText = strap.GetRunsText();
            if (!string.IsNullOrWhiteSpace(strapText))
            {
                authorName ??= strapText;
            }

            if (strap.TryGetProperty("runs", out var strapRuns) && strapRuns.ValueKind == JsonValueKind.Array)
            {
                foreach (var run in strapRuns.EnumerateArray())
                {
                    if (run.TryNavigate(out var be, "navigationEndpoint", "browseEndpoint"))
                    {
                        authorBrowseId ??= be.GetStringOrNull("browseId");
                        break;
                    }
                }
            }
        }

        if (header.TryGetProperty("secondSubtitle", out var secondSub))
        {
            // "[views •] song count • length". The text is localized, so go by position: the last two
            // parts are the stats, and anything before them (views) belongs with the subtitle.
            var parts = (secondSub.GetRunsText() ?? string.Empty)
                .Split(['•', '·'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var statsStart = Math.Max(0, parts.Length - 2);
            if (parts.Length > 0)
            {
                serverStats = string.Join(" · ", parts[statsStart..]);
            }

            if (statsStart > 0)
            {
                var other = string.Join(" · ", parts[..statsStart]);
                subtitle = string.IsNullOrWhiteSpace(subtitle) ? other : $"{subtitle} · {other}";
            }
        }

        if (header.TryNavigate(out var descText, "description", "musicDescriptionShelfRenderer", "description"))
        {
            description = descText.GetRunsText();
        }
        else if (header.TryGetProperty("description", out var directDesc))
        {
            description = directDesc.GetRunsText();
        }

        if (header.TryGetProperty("thumbnail", out var th))
        {
            thumbUrl = th.ExtractBestThumbnailUrl();
        }

        if (string.IsNullOrWhiteSpace(playlistId) &&
            header.TryGetProperty("buttons", out var buttons) &&
            buttons.ValueKind == JsonValueKind.Array)
        {
            foreach (var btn in buttons.EnumerateArray())
            {
                if (btn.TryNavigate(out var pid, "musicPlayButtonRenderer", "playNavigationEndpoint", "watchEndpoint", "playlistId") &&
                    pid.ValueKind == JsonValueKind.String)
                {
                    playlistId = pid.AsStringOrNull();
                    break;
                }

                if (btn.TryNavigate(out var wpid, "musicPlayButtonRenderer", "playNavigationEndpoint", "watchPlaylistEndpoint", "playlistId") &&
                    wpid.ValueKind == JsonValueKind.String)
                {
                    playlistId = wpid.AsStringOrNull();
                    break;
                }
            }
        }
    }

    private static void CollectCollectionTracks(
        JsonElement root,
        List<Track> tracks,
        AlbumRef? fallbackAlbum,
        string? fallbackThumbnail,
        bool isLikedSongs,
        ref string? continuation,
        ref int skippedItems)
    {
        // Continuation append path (VLLM & long playlists)
        if (root.TryGetProperty("onResponseReceivedActions", out var actions) &&
            actions.ValueKind == JsonValueKind.Array)
        {
            foreach (var action in actions.EnumerateArray())
            {
                if (action.TryNavigate(out var contItems, "appendContinuationItemsAction", "continuationItems") &&
                    contItems.ValueKind == JsonValueKind.Array)
                {
                    ExtractTracksFromArray(contItems, tracks, fallbackAlbum, fallbackThumbnail, isLikedSongs, ref continuation, ref skippedItems);
                }
            }

            if (tracks.Count > 0 || !string.IsNullOrWhiteSpace(continuation))
            {
                return;
            }
        }

        // A reloaded list (filter chip, sort): sectionListContinuation holding the track shelf.
        if (root.TryNavigate(out var reloaded, "continuationContents", "sectionListContinuation", "contents") &&
            reloaded.ValueKind == JsonValueKind.Array)
        {
            foreach (var section in reloaded.EnumerateArray())
            {
                if (section.TryGetProperty("musicPlaylistShelfRenderer", out var reloadedShelf) ||
                    section.TryGetProperty("musicShelfRenderer", out reloadedShelf))
                {
                    continuation ??= reloadedShelf.ExtractContinuationToken();
                    if (reloadedShelf.TryGetProperty("contents", out var reloadedItems) && reloadedItems.ValueKind == JsonValueKind.Array)
                    {
                        ExtractTracksFromArray(reloadedItems, tracks, fallbackAlbum, fallbackThumbnail, isLikedSongs, ref continuation, ref skippedItems);
                    }

                    return;
                }
            }
        }

        if (root.TryNavigate(out var contShelf, "continuationContents", "musicPlaylistShelfContinuation") ||
            root.TryNavigate(out contShelf, "continuationContents", "musicShelfContinuation"))
        {
            continuation ??= contShelf.ExtractContinuationToken();
            if (contShelf.TryGetProperty("contents", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                ExtractTracksFromArray(items, tracks, fallbackAlbum, fallbackThumbnail, isLikedSongs, ref continuation, ref skippedItems);
            }

            return;
        }

        // Standard desktop twoColumnBrowseResultsRenderer -> secondaryContents
        if (root.TryNavigate(
                out var secContents,
                "contents",
                "twoColumnBrowseResultsRenderer",
                "secondaryContents",
                "sectionListRenderer",
                "contents") &&
            secContents.ValueKind == JsonValueKind.Array)
        {
            // Only the first track shelf is the collection itself; later shelves (e.g. a playlist's
            // "Suggestions") must not be merged into its track list.
            foreach (var section in secContents.EnumerateArray())
            {
                if (section.TryGetProperty("musicPlaylistShelfRenderer", out var plShelf))
                {
                    continuation ??= plShelf.ExtractContinuationToken();
                    if (plShelf.TryGetProperty("contents", out var items) && items.ValueKind == JsonValueKind.Array)
                    {
                        ExtractTracksFromArray(items, tracks, fallbackAlbum, fallbackThumbnail, isLikedSongs, ref continuation, ref skippedItems);
                    }

                    break;
                }

                if (section.TryGetProperty("musicShelfRenderer", out var shelf))
                {
                    continuation ??= shelf.ExtractContinuationToken();
                    if (shelf.TryGetProperty("contents", out var items) && items.ValueKind == JsonValueKind.Array)
                    {
                        ExtractTracksFromArray(items, tracks, fallbackAlbum, fallbackThumbnail, isLikedSongs, ref continuation, ref skippedItems);
                    }

                    break;
                }
            }

            if (tracks.Count > 0)
            {
                return;
            }
        }

        // Fallback: singleColumnBrowseResultsRenderer
        if (root.TryNavigate(out var tabs, "contents", "singleColumnBrowseResultsRenderer", "tabs") &&
            tabs.ValueKind == JsonValueKind.Array)
        {
            foreach (var tab in tabs.EnumerateArray())
            {
                if (tab.TryNavigate(out var secList, "tabRenderer", "content", "sectionListRenderer", "contents") &&
                    secList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var section in secList.EnumerateArray())
                    {
                        if (section.TryGetProperty("musicPlaylistShelfRenderer", out var plShelf) &&
                            plShelf.TryGetProperty("contents", out var plItems) &&
                            plItems.ValueKind == JsonValueKind.Array)
                        {
                            continuation ??= plShelf.ExtractContinuationToken();
                            ExtractTracksFromArray(plItems, tracks, fallbackAlbum, fallbackThumbnail, isLikedSongs, ref continuation, ref skippedItems);
                        }
                        else if (section.TryGetProperty("musicShelfRenderer", out var shelf) &&
                                 shelf.TryGetProperty("contents", out var items) &&
                                 items.ValueKind == JsonValueKind.Array)
                        {
                            continuation ??= shelf.ExtractContinuationToken();
                            ExtractTracksFromArray(items, tracks, fallbackAlbum, fallbackThumbnail, isLikedSongs, ref continuation, ref skippedItems);
                        }
                    }
                }
            }
        }
    }

    private static void ExtractTracksFromArray(
        JsonElement array,
        List<Track> tracks,
        AlbumRef? fallbackAlbum,
        string? fallbackThumbnail,
        bool isLikedSongs,
        ref string? continuation,
        ref int skippedItems)
    {
        foreach (var item in array.EnumerateArray())
        {
            var cont = JsonElementExtensions.TryExtractContinuationFromItem(item);
            if (!string.IsNullOrWhiteSpace(cont))
            {
                continuation = cont;
                continue;
            }

            if (item.TryGetProperty("musicResponsiveListItemRenderer", out var row))
            {
                var track = RendererParsers.ParseResponsiveTrack(row, fallbackAlbum, fallbackThumbnail, defaultLiked: isLikedSongs);
                if (track is not null)
                {
                    tracks.Add(track);
                    continue;
                }
            }

            // An unreadable row, or something unknown (possibly the link to the next page).
            skippedItems++;
        }
    }
}
