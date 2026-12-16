using System.Text.Json;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsing;

namespace Boombox.InnerTube.Parsers;

/// <summary>
/// Shared defensive renderer parsers for InnerTube WEB_REMIX UI components.
/// </summary>
public static class RendererParsers
{
    public static Track? ParseResponsiveTrack(JsonElement item, AlbumRef? fallbackAlbum = null, string? fallbackThumbnailUrl = null, bool defaultLiked = false)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var videoId = ExtractVideoId(item);
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return null;
        }

        string? title = null;
        var artists = new List<ArtistRef>();
        AlbumRef? album = null;
        var duration = TimeSpan.Zero;

        if (item.TryGetProperty("flexColumns", out var flexColumns) && flexColumns.ValueKind == JsonValueKind.Array)
        {
            var colIndex = 0;
            foreach (var col in flexColumns.EnumerateArray())
            {
                if (!col.TryNavigate(out var textObj, "musicResponsiveListItemFlexColumnRenderer", "text"))
                {
                    colIndex++;
                    continue;
                }

                if (colIndex == 0)
                {
                    title = textObj.GetRunsText();
                }
                else if (textObj.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
                {
                    ParseMetadataRuns(runs, artists, ref album, ref duration);
                }

                colIndex++;
            }
        }

        if (duration == TimeSpan.Zero &&
            item.TryGetProperty("fixedColumns", out var fixedColumns) &&
            fixedColumns.ValueKind == JsonValueKind.Array)
        {
            foreach (var col in fixedColumns.EnumerateArray())
            {
                if (col.TryNavigate(out var textObj, "musicResponsiveListItemFixedColumnRenderer", "text"))
                {
                    var parsed = JsonElementExtensions.ParseDurationText(textObj.GetRunsText());
                    if (parsed > TimeSpan.Zero)
                    {
                        duration = parsed;
                        break;
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        // Videos and episodes ask for a 16:9 picture: a square box makes the server crop it.
        var musicVideoType = ExtractMusicVideoType(item);
        string? thumbUrl = null;
        if (item.TryGetProperty("thumbnail", out var thumb))
        {
            thumbUrl = MusicVideoTypes.IsWideMedia(musicVideoType)
                ? JsonElementExtensions.NormalizeThumbnailUrl(thumb.ExtractBestThumbnailUrl(), 320, 180)
                : JsonElementExtensions.NormalizeThumbnailUrl(thumb.ExtractBestThumbnailUrl(), 256);
        }

        thumbUrl ??= fallbackThumbnailUrl;
        album ??= fallbackAlbum;

        var setVideoId = ExtractSetVideoId(item);
        var isLiked = ExtractIsLiked(item) ?? defaultLiked;
        var (rankText, rankTrend) = ExtractRank(item);
        var library = ExtractLibraryTokens(item);

        return new Track(
            VideoId: videoId,
            Title: title,
            Artists: artists,
            Album: album,
            Duration: duration,
            ThumbnailUrl: thumbUrl,
            IsLiked: isLiked,
            SetVideoId: setVideoId)
        {
            IsExplicit = HasExplicitBadge(item),
            IsDisliked = ExtractIsDisliked(item),
            MusicVideoType = musicVideoType,
            IsAvailable = !string.Equals(
                item.GetStringOrNull("musicItemRendererDisplayPolicy"),
                "MUSIC_ITEM_RENDERER_DISPLAY_POLICY_GREY_OUT",
                StringComparison.Ordinal),
            RankText = rankText,
            RankTrend = rankTrend,
            IndexText = item.TryGetProperty("index", out var indexEl) ? NullIfBlank(indexEl.GetRunsText()) : null,
            PlayCountText = FindPlayCount(item),
            IsInLibrary = library.InLibrary,
            LibraryAddToken = library.AddToken,
            LibraryRemoveToken = library.RemoveToken,
            FeedbackActions = ExtractFeedbackActions(item)
        };
    }

    private static string? NullIfBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>Chart rows: customIndexColumn.musicCustomIndexColumnRenderer { text, icon.iconType }.</summary>
    public static (string? Rank, string? Trend) ExtractRank(JsonElement item)
    {
        if (!item.TryNavigate(out var column, "customIndexColumn", "musicCustomIndexColumnRenderer"))
        {
            return (null, null);
        }

        var rank = column.TryGetProperty("text", out var text) ? NullIfBlank(text.GetRunsText()) : null;
        var icon = column.TryNavigate(out var iconType, "icon", "iconType") ? iconType.AsStringOrNull() : null;
        var trend = icon switch
        {
            "ARROW_DROP_UP" => "up",
            "ARROW_DROP_DOWN" => "down",
            "ARROW_CHART_NEUTRAL" => "same",
            _ => null
        };
        return (rank, trend);
    }

    private static string? FindPlayCount(JsonElement item)
    {
        if (!item.TryGetProperty("flexColumns", out var columns) || columns.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var col in columns.EnumerateArray())
        {
            if (col.TryNavigate(out var runs, "musicResponsiveListItemFlexColumnRenderer", "text", "runs") &&
                runs.ValueKind == JsonValueKind.Array)
            {
                foreach (var run in runs.EnumerateArray())
                {
                    var text = run.GetStringOrNull("text")?.Trim();
                    if (!string.IsNullOrEmpty(text) &&
                        (text.EndsWith("재생", StringComparison.Ordinal) || text.EndsWith(" plays", StringComparison.OrdinalIgnoreCase)) &&
                        text.Any(char.IsDigit))
                    {
                        return text;
                    }
                }
            }
        }

        return null;
    }

    private static bool IsLibraryToggleIcon(string? icon)
        => icon is "LIBRARY_ADD" or "LIBRARY_REMOVE" or "LIBRARY_SAVED" or "BOOKMARK_BORDER" or "BOOKMARK";

    /// <summary>
    /// The song-level "보관함에 저장 / 보관함에서 삭제" toggle (toggleMenuServiceItemRenderer with a
    /// LIBRARY_ADD / LIBRARY_REMOVE icon), which is separate from the like button.
    /// </summary>
    public static (bool? InLibrary, string? AddToken, string? RemoveToken) ExtractLibraryTokens(JsonElement item)
    {
        if (!item.TryNavigate(out var items, "menu", "menuRenderer", "items") || items.ValueKind != JsonValueKind.Array)
        {
            return (null, null, null);
        }

        foreach (var entry in items.EnumerateArray())
        {
            if (!entry.TryGetProperty("toggleMenuServiceItemRenderer", out var toggle) ||
                !toggle.TryNavigate(out var iconEl, "defaultIcon", "iconType"))
            {
                continue;
            }

            var icon = iconEl.AsStringOrNull();
            if (!IsLibraryToggleIcon(icon))
            {
                continue;
            }

            var defaultToken = toggle.TryNavigate(out var d, "defaultServiceEndpoint", "feedbackEndpoint", "feedbackToken") ? d.AsStringOrNull() : null;
            var toggledToken = toggle.TryNavigate(out var t, "toggledServiceEndpoint", "feedbackEndpoint", "feedbackToken") ? t.AsStringOrNull() : null;
            var toggled = toggle.GetBoolOrNull("isToggled") == true;

            // Default action "보관함에 저장" (BOOKMARK_BORDER / LIBRARY_ADD): saved only when toggled.
            // Default action "보관함에서 삭제" (BOOKMARK / LIBRARY_REMOVE / LIBRARY_SAVED): saved unless toggled.
            return icon is "LIBRARY_ADD" or "BOOKMARK_BORDER"
                ? (toggled, defaultToken, toggledToken)
                : (!toggled, toggledToken, defaultToken);
        }

        return (null, null, null);
    }

    /// <summary>First reloadContinuationData.continuation under <paramref name="element"/>.</summary>
    public static string? FindReloadContinuation(JsonElement element, int depth = 0)
    {
        if (depth > 12)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name == "reloadContinuationData")
                {
                    return property.Value.GetStringOrNull("continuation");
                }

                if (FindReloadContinuation(property.Value, depth + 1) is { } nested)
                {
                    return nested;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (FindReloadContinuation(item, depth + 1) is { } nested)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    /// <summary>All values named <paramref name="key"/> under <paramref name="element"/>.</summary>
    public static IEnumerable<JsonElement> FindAllProperties(JsonElement element, string key, int depth = 0)
    {
        if (depth > 40)
        {
            yield break;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name == key)
                {
                    yield return property.Value;
                }

                foreach (var nested in FindAllProperties(property.Value, key, depth + 1))
                {
                    yield return nested;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var nested in FindAllProperties(item, key, depth + 1))
                {
                    yield return nested;
                }
            }
        }
    }

    /// <summary>
    /// Library "정렬 기준": musicSortFilterButtonRenderer → musicMultiSelectMenuItemRenderer options;
    /// the selected one is the option whose title the button shows.
    /// </summary>
    public static IReadOnlyList<ReloadOption> ParseSortFilterButton(JsonElement root)
    {
        foreach (var button in FindAllProperties(root, "musicSortFilterButtonRenderer"))
        {
            var current = button.TryGetProperty("title", out var titleEl) ? titleEl.GetRunsText() : null;
            if (!button.TryNavigate(out var options, "menu", "musicMultiSelectMenuRenderer", "options") ||
                options.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var result = new List<ReloadOption>();
            foreach (var option in options.EnumerateArray())
            {
                if (!option.TryGetProperty("musicMultiSelectMenuItemRenderer", out var item) ||
                    !item.TryGetProperty("title", out var label) ||
                    NullIfBlank(label.GetRunsText()) is not { } text ||
                    !item.TryGetProperty("selectedCommand", out var command) ||
                    FindReloadContinuation(command) is not { Length: > 0 } token)
                {
                    continue;
                }

                result.Add(new ReloadOption(text, token, string.Equals(text, current, StringComparison.Ordinal)));
            }

            if (result.Count > 0)
            {
                return result;
            }
        }

        return [];
    }

    /// <summary>Chips that reload a list (browseSectionListReloadEndpoint), e.g. liked-songs moods.</summary>
    public static IReadOnlyList<ReloadOption> ParseReloadChips(JsonElement root)
    {
        var result = new List<ReloadOption>();
        foreach (var chip in FindAllProperties(root, "chipCloudChipRenderer"))
        {
            if (chip.TryGetProperty("text", out var textEl) &&
                NullIfBlank(textEl.GetRunsText()) is { } text &&
                chip.TryNavigate(out var reload, "navigationEndpoint", "browseSectionListReloadEndpoint") &&
                FindReloadContinuation(reload) is { Length: > 0 } token)
            {
                result.Add(new ReloadOption(text, token, chip.GetBoolOrNull("isSelected") == true));
            }
        }

        return result;
    }

    /// <summary>Your playlist's sort menu: sortFilterSubMenuRenderer items backed by playlistEditEndpoint.</summary>
    public static IReadOnlyList<PlaylistSortOption> ParsePlaylistSortMenu(JsonElement root)
    {
        foreach (var menu in FindAllProperties(root, "sortFilterSubMenuRenderer"))
        {
            if (!menu.TryGetProperty("subMenuItems", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var result = new List<PlaylistSortOption>();
            foreach (var item in items.EnumerateArray())
            {
                if (item.GetStringOrNull("title") is { Length: > 0 } title &&
                    item.TryNavigate(out var endpoint, "serviceEndpoint", "playlistEditEndpoint"))
                {
                    result.Add(new PlaylistSortOption(title, endpoint.GetRawText(), item.GetBoolOrNull("selected") == true));
                }
            }

            if (result.Count > 0)
            {
                return result;
            }
        }

        return [];
    }

    /// <summary>Plain menu items whose service endpoint is a feedback call, with the server's label.</summary>
    public static IReadOnlyList<MenuFeedbackAction> ExtractFeedbackActions(JsonElement item)
    {
        if (!item.TryNavigate(out var items, "menu", "menuRenderer", "items") || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var actions = new List<MenuFeedbackAction>();
        foreach (var entry in items.EnumerateArray())
        {
            // Toggles such as 다시 듣기에 고정 (KEEP): offer whichever side applies now.
            if (entry.TryGetProperty("toggleMenuServiceItemRenderer", out var toggle) &&
                toggle.TryNavigate(out var toggleIcon, "defaultIcon", "iconType") &&
                !IsLibraryToggleIcon(toggleIcon.AsStringOrNull()))
            {
                var isToggled = toggle.GetBoolOrNull("isToggled") == true;
                var side = isToggled ? "toggled" : "default";
                if (toggle.TryNavigate(out var sideToken, side + "ServiceEndpoint", "feedbackEndpoint", "feedbackToken") &&
                    sideToken.AsStringOrNull() is { Length: > 0 } toggleToken &&
                    toggle.TryGetProperty(side + "Text", out var sideText) &&
                    NullIfBlank(sideText.GetRunsText()) is { } toggleText)
                {
                    var sideIcon = toggle.TryNavigate(out var si, side + "Icon", "iconType") ? si.AsStringOrNull() : toggleIcon.AsStringOrNull();
                    actions.Add(new MenuFeedbackAction(toggleText, toggleToken, sideIcon));
                }

                continue;
            }

            if (entry.TryGetProperty("menuServiceItemRenderer", out var service) &&
                service.TryNavigate(out var token, "serviceEndpoint", "feedbackEndpoint", "feedbackToken") &&
                token.AsStringOrNull() is { Length: > 0 } feedbackToken &&
                service.TryGetProperty("text", out var textEl) &&
                NullIfBlank(textEl.GetRunsText()) is { } text)
            {
                var icon = service.TryNavigate(out var iconEl, "icon", "iconType") ? iconEl.AsStringOrNull() : null;
                actions.Add(new MenuFeedbackAction(text, feedbackToken, icon));
            }
        }

        return actions;
    }

    /// <summary>Rows mark explicit tracks with a MUSIC_EXPLICIT_BADGE inline badge.</summary>
    public static bool HasExplicitBadge(JsonElement item)
    {
        foreach (var key in new[] { "badges", "subtitleBadges", "subtitleBadge" })
        {
            if (item.TryGetProperty(key, out var badges) &&
                badges.GetRawText().Contains("MUSIC_EXPLICIT_BADGE", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static bool ExtractIsDisliked(JsonElement item)
    {
        if (item.TryNavigate(out var topLevelButtons, "menu", "menuRenderer", "topLevelButtons") &&
            topLevelButtons.ValueKind == JsonValueKind.Array)
        {
            foreach (var btn in topLevelButtons.EnumerateArray())
            {
                if (btn.TryNavigate(out var status, "likeButtonRenderer", "likeStatus") &&
                    status.ValueKind == JsonValueKind.String)
                {
                    return string.Equals(status.AsStringOrNull(), "DISLIKE", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        return false;
    }

    public static BrowseItem? ParseResponsiveBrowseItem(JsonElement item, BrowseItemKind? hintKind = null)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // A row with a playable videoId is a song, unless the row itself opens an album, artist or
        // playlist: those can have a videoId too, for their play button.
        var track = OpensCollectionOrArtist(item) ? null : ParseResponsiveTrack(item);
        if (track is not null)
        {
            return new BrowseItem(
                Kind: BrowseItemKind.Track,
                Title: track.Title,
                Subtitle: track.ArtistsDisplay,
                ThumbnailUrl: track.ThumbnailUrl,
                BrowseId: track.Album?.BrowseId,
                Track: track);
        }

        var browseId = ExtractBrowseId(item, out var pageType, out var browseParams);
        if (string.IsNullOrWhiteSpace(browseId))
        {
            return null;
        }

        string? title = null;
        string? subtitle = null;
        IReadOnlyList<TextLink>? subtitleRuns = null;
        if (item.TryGetProperty("flexColumns", out var flexColumns) && flexColumns.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var col in flexColumns.EnumerateArray())
            {
                if (col.TryNavigate(out var textObj, "musicResponsiveListItemFlexColumnRenderer", "text"))
                {
                    var txt = textObj.GetRunsText();
                    if (idx == 0)
                    {
                        title = txt;
                    }
                    else if (idx == 1 && !string.IsNullOrWhiteSpace(txt))
                    {
                        subtitle = txt;
                        subtitleRuns = ParseTextLinks(textObj);
                    }
                }

                idx++;
            }
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        string? thumbUrl = null;
        if (item.TryGetProperty("thumbnail", out var thumb))
        {
            thumbUrl = JsonElementExtensions.NormalizeThumbnailUrl(thumb.ExtractBestThumbnailUrl(), 256);
        }

        var kind = hintKind ?? ClassifyBrowseKind(browseId, pageType);
        var playlistId = ExtractOverlayPlaylistId(item);

        return new BrowseItem(
            Kind: kind,
            Title: title,
            Subtitle: subtitle,
            ThumbnailUrl: thumbUrl,
            BrowseId: browseId,
            BrowseParams: browseParams,
            PlaylistId: playlistId,
            SubtitleRuns: subtitleRuns);
    }

    /// <summary>
    /// Only the row's own link counts. Links on its text are no sign of what the row is: songs link
    /// to their artist and album there.
    /// </summary>
    private static bool OpensCollectionOrArtist(JsonElement item)
    {
        if (!item.TryNavigate(out var endpoint, "navigationEndpoint", "browseEndpoint") ||
            endpoint.GetStringOrNull("browseId") is not { Length: > 0 } browseId)
        {
            return false;
        }

        var pageType = endpoint.TryNavigate(
            out var pt,
            "browseEndpointContextSupportedConfigs",
            "browseEndpointContextMusicConfig",
            "pageType")
            ? pt.AsStringOrNull()
            : null;
        return ClassifyBrowseKind(browseId, pageType)
            is BrowseItemKind.Album or BrowseItemKind.Artist or BrowseItemKind.Playlist;
    }

    public static BrowseItem? ParseTwoRowItem(JsonElement item)
    {
        var parsed = ParseTwoRowItemCore(item);
        if (parsed is null)
        {
            return null;
        }

        parsed = parsed with { FeedbackActions = ExtractFeedbackActions(item) };
        return parsed.Kind == BrowseItemKind.Playlist ? parsed with { IsOwned = HasOwnerMenu(item) } : parsed;
    }

    private static BrowseItem? ParseTwoRowItemCore(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetRunsText() : null;
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var subtitle = item.TryGetProperty("subtitle", out var subEl) ? subEl.GetRunsText() : null;
        var subtitleRuns = ParseTextLinks(subEl);
        var isVideo = IsWideTwoRowItem(item);
        string? thumbUrl = null;
        if (item.TryGetProperty("thumbnailRenderer", out var thumbRenderer))
        {
            var best = thumbRenderer.ExtractBestThumbnailUrl();
            thumbUrl = isVideo
                ? JsonElementExtensions.NormalizeThumbnailUrl(best, 544, 306)
                : JsonElementExtensions.NormalizeThumbnailUrl(best, 256);
        }

        // Check direct watchEndpoint (single song / video card on Home or Explore)
        if (item.TryNavigate(out var watchEndpoint, "navigationEndpoint", "watchEndpoint") ||
            item.TryNavigate(out watchEndpoint, "navigationEndpoint", "watchPlaylistEndpoint"))
        {
            var videoId = watchEndpoint.GetStringOrNull("videoId");
            var watchPlaylistId = watchEndpoint.GetStringOrNull("playlistId");
            var watchParams = watchEndpoint.GetStringOrNull("params");

            // "My mix", artist/mood mixes and radios: play through /next, there is no detail page.
            if (IsDynamicMixId(watchPlaylistId))
            {
                Track? seed = null;
                if (!string.IsNullOrWhiteSpace(videoId))
                {
                    seed = new Track(videoId, title, [], ThumbnailUrl: thumbUrl) { MusicVideoType = ReadMusicVideoType(watchEndpoint) };
                }

                return new BrowseItem(
                    Kind: BrowseItemKind.Mix,
                    Title: title,
                    Subtitle: subtitle,
                    ThumbnailUrl: thumbUrl,
                    PlaylistId: watchPlaylistId,
                    Track: seed,
                    SubtitleRuns: subtitleRuns,
                    WatchParams: watchParams);
            }

            if (!string.IsNullOrWhiteSpace(videoId))
            {
                var artists = new List<ArtistRef>();
                AlbumRef? album = null;
                var duration = TimeSpan.Zero;
                if (subEl.ValueKind == JsonValueKind.Object &&
                    subEl.TryGetProperty("runs", out var subRuns) &&
                    subRuns.ValueKind == JsonValueKind.Array)
                {
                    ParseMetadataRuns(subRuns, artists, ref album, ref duration);
                }

                var track = new Track(
                    VideoId: videoId,
                    Title: title,
                    Artists: artists,
                    Album: album,
                    Duration: duration,
                    ThumbnailUrl: thumbUrl)
                {
                    MusicVideoType = ReadMusicVideoType(watchEndpoint)
                };

                return new BrowseItem(
                    Kind: BrowseItemKind.Track,
                    Title: title,
                    Subtitle: subtitle ?? track.ArtistsDisplay,
                    ThumbnailUrl: thumbUrl,
                    PlaylistId: watchPlaylistId,
                    Track: track,
                    IsVideo: isVideo,
                    SubtitleRuns: subtitleRuns);
            }

            if (!string.IsNullOrWhiteSpace(watchPlaylistId))
            {
                return new BrowseItem(
                    Kind: BrowseItemKind.Playlist,
                    Title: title,
                    Subtitle: subtitle,
                    ThumbnailUrl: thumbUrl,
                    BrowseId: watchPlaylistId.StartsWith("VL", StringComparison.Ordinal) ? watchPlaylistId : $"VL{watchPlaylistId}",
                    PlaylistId: watchPlaylistId,
                    SubtitleRuns: subtitleRuns);
            }
        }

        if (item.TryNavigate(out var browseEndpoint, "navigationEndpoint", "browseEndpoint"))
        {
            var browseId = browseEndpoint.GetStringOrNull("browseId");
            if (string.IsNullOrWhiteSpace(browseId))
            {
                return null;
            }

            var browseParams = browseEndpoint.GetStringOrNull("params");
            var pageType = browseEndpoint.TryNavigate(
                out var pt,
                "browseEndpointContextSupportedConfigs",
                "browseEndpointContextMusicConfig",
                "pageType")
                ? pt.AsStringOrNull()
                : null;

            var kind = ClassifyBrowseKind(browseId, pageType);
            var playlistId = ExtractOverlayPlaylistId(item);
            if (string.IsNullOrWhiteSpace(playlistId) && browseId.StartsWith("VL", StringComparison.Ordinal))
            {
                playlistId = browseId[2..];
            }

            return new BrowseItem(
                Kind: kind,
                Title: title,
                Subtitle: subtitle,
                ThumbnailUrl: thumbUrl,
                BrowseId: browseId,
                BrowseParams: browseParams,
                PlaylistId: playlistId,
                IsVideo: isVideo && kind != BrowseItemKind.Artist,
                SubtitleRuns: subtitleRuns);
        }

        return null;
    }

    /// <summary>
    /// Detects music-video style (16:9) two-row cards. YouTube Music marks them with a
    /// RECTANGLE_16_9 aspect ratio; fall back to the video type and the thumbnail's own size.
    /// </summary>
    private static bool IsWideTwoRowItem(JsonElement item)
    {
        if (item.GetStringOrNull("aspectRatio") is { } aspect)
        {
            if (aspect.Contains("16_9", StringComparison.Ordinal))
            {
                return true;
            }

            if (aspect.Contains("SQUARE", StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (item.TryNavigate(out var videoType, "navigationEndpoint", "watchEndpoint", "watchEndpointMusicSupportedConfigs", "watchEndpointMusicConfig", "musicVideoType") &&
            videoType.ValueKind == JsonValueKind.String &&
            videoType.AsStringOrNull() is { } type &&
            type != "MUSIC_VIDEO_TYPE_ATV")
        {
            return true;
        }

        if (item.TryNavigate(out var thumbs, "thumbnailRenderer", "musicThumbnailRenderer", "thumbnail", "thumbnails") &&
            thumbs.ValueKind == JsonValueKind.Array)
        {
            var bestWidth = 0;
            var bestHeight = 0;
            foreach (var t in thumbs.EnumerateArray())
            {
                var w = t.GetInt32OrNull("width") ?? 0;
                if (w >= bestWidth)
                {
                    bestWidth = w;
                    bestHeight = t.GetInt32OrNull("height") ?? 0;
                }
            }

            return bestHeight > 0 && bestWidth >= bestHeight * 1.5;
        }

        return false;
    }

    public static BrowseItem? ParseNavigationButton(JsonElement button)
    {
        if (button.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var label = button.TryGetProperty("buttonText", out var textEl) ? textEl.GetRunsText() : null;
        if (string.IsNullOrWhiteSpace(label))
        {
            return null;
        }

        if (!button.TryNavigate(out var browseEndpoint, "clickCommand", "browseEndpoint"))
        {
            return null;
        }

        var browseId = browseEndpoint.GetStringOrNull("browseId");
        var browseParams = browseEndpoint.GetStringOrNull("params");
        if (string.IsNullOrWhiteSpace(browseId))
        {
            return null;
        }

        return new BrowseItem(
            Kind: BrowseItemKind.Category,
            Title: label,
            BrowseId: browseId,
            BrowseParams: browseParams)
        {
            // Sent as an unsigned ARGB number, e.g. 4291611852 = #FFCCCCCC.
            StripeColor = button.TryNavigate(out var stripe, "solid", "leftStripeColor") &&
                          stripe.ValueKind == JsonValueKind.Number &&
                          stripe.TryGetUInt32(out var argb)
                ? argb
                : null
        };
    }

    public static IReadOnlyList<MoodChip> ParseMoodChips(JsonElement root)
    {
        var chips = new List<MoodChip>();
        CollectMoodChips(root, chips);
        return chips;
    }

    private static void CollectMoodChips(JsonElement element, List<MoodChip> chips)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("chipCloudChipRenderer", out var chip) &&
                chip.ValueKind == JsonValueKind.Object)
            {
                var label = chip.TryGetProperty("text", out var t) ? t.GetRunsText() : null;
                var isSelected = chip.GetBoolOrNull("isSelected") ?? false;
                string? browseParams = null;

                if (chip.TryNavigate(out var bp, "navigationEndpoint", "browseEndpoint", "params") &&
                    bp.ValueKind == JsonValueKind.String)
                {
                    browseParams = bp.AsStringOrNull();
                }
                else if (chip.TryNavigate(out var sp, "navigationEndpoint", "searchEndpoint", "params") &&
                         sp.ValueKind == JsonValueKind.String)
                {
                    browseParams = sp.AsStringOrNull();
                }

                if (!string.IsNullOrWhiteSpace(label) && !chips.Any(c => string.Equals(c.Label, label, StringComparison.OrdinalIgnoreCase)))
                {
                    chips.Add(new MoodChip(label, browseParams, isSelected));
                }

                return;
            }

            foreach (var prop in element.EnumerateObject())
            {
                CollectMoodChips(prop.Value, chips);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                CollectMoodChips(item, chips);
            }
        }
    }

    /// <summary>
    /// Splits a text element's runs into <see cref="TextLink"/>s, keeping the artist / album /
    /// playlist target of runs that have a browseEndpoint. Returns null when there are no runs.
    /// </summary>
    public static IReadOnlyList<TextLink>? ParseTextLinks(JsonElement textElement)
    {
        if (textElement.ValueKind != JsonValueKind.Object ||
            !textElement.TryGetProperty("runs", out var runs) ||
            runs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var links = new List<TextLink>();
        foreach (var run in runs.EnumerateArray())
        {
            var text = run.GetStringOrNull("text");
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            if (run.TryNavigate(out var browseEndpoint, "navigationEndpoint", "browseEndpoint") &&
                browseEndpoint.GetStringOrNull("browseId") is { Length: > 0 } browseId)
            {
                var pageType = browseEndpoint.TryNavigate(
                    out var pt,
                    "browseEndpointContextSupportedConfigs",
                    "browseEndpointContextMusicConfig",
                    "pageType")
                    ? pt.AsStringOrNull()
                    : null;

                var kind = ClassifyBrowseKind(browseId, pageType);
                if (kind is BrowseItemKind.Artist or BrowseItemKind.Album or BrowseItemKind.Playlist)
                {
                    links.Add(new TextLink(text, kind, browseId));
                    continue;
                }
            }

            links.Add(new TextLink(text));
        }

        return links.Count > 0 ? links : null;
    }

    public static BrowseItemKind ClassifyBrowseKind(string browseId, string? pageType)
    {
        if (pageType is "MUSIC_PAGE_TYPE_ALBUM" || browseId.StartsWith("MPREb_", StringComparison.Ordinal))
        {
            return BrowseItemKind.Album;
        }

        if (pageType is "MUSIC_PAGE_TYPE_ARTIST" or "MUSIC_PAGE_TYPE_LIBRARY_ARTIST" or "MUSIC_PAGE_TYPE_USER_CHANNEL" ||
            browseId.StartsWith("UC", StringComparison.Ordinal) ||
            browseId.StartsWith("MPLA", StringComparison.Ordinal))
        {
            return BrowseItemKind.Artist;
        }

        if (pageType is "MUSIC_PAGE_TYPE_PLAYLIST" || browseId.StartsWith("VL", StringComparison.Ordinal))
        {
            return BrowseItemKind.Playlist;
        }

        return BrowseItemKind.Category;
    }

    public static string? ExtractVideoId(JsonElement item)
    {
        if (item.TryNavigate(out var directId, "playlistItemData", "videoId") &&
            directId.ValueKind == JsonValueKind.String)
        {
            return directId.AsStringOrNull();
        }

        if (item.TryNavigate(
                out var overlayId,
                "overlay",
                "musicItemThumbnailOverlayRenderer",
                "content",
                "musicPlayButtonRenderer",
                "playNavigationEndpoint",
                "watchEndpoint",
                "videoId") &&
            overlayId.ValueKind == JsonValueKind.String)
        {
            return overlayId.AsStringOrNull();
        }

        if (item.TryGetProperty("flexColumns", out var flexColumns) &&
            flexColumns.ValueKind == JsonValueKind.Array &&
            flexColumns.GetArrayLength() > 0 &&
            flexColumns[0].TryNavigate(
                out var runs,
                "musicResponsiveListItemFlexColumnRenderer",
                "text",
                "runs") &&
            runs.ValueKind == JsonValueKind.Array &&
            runs.GetArrayLength() > 0 &&
            runs[0].TryNavigate(out var navVid, "navigationEndpoint", "watchEndpoint", "videoId") &&
            navVid.ValueKind == JsonValueKind.String)
        {
            return navVid.AsStringOrNull();
        }

        return null;
    }

    /// <summary>
    /// <c>musicVideoType</c> of a list row: its play button, else its title link, else its own
    /// navigation endpoint (cards, queue rows).
    /// </summary>
    public static string? ExtractMusicVideoType(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (item.TryNavigate(
                out var overlayWatch,
                "overlay",
                "musicItemThumbnailOverlayRenderer",
                "content",
                "musicPlayButtonRenderer",
                "playNavigationEndpoint",
                "watchEndpoint") &&
            ReadMusicVideoType(overlayWatch) is { } fromOverlay)
        {
            return fromOverlay;
        }

        if (item.TryGetProperty("flexColumns", out var flexColumns) &&
            flexColumns.ValueKind == JsonValueKind.Array &&
            flexColumns.GetArrayLength() > 0 &&
            flexColumns[0].TryNavigate(out var runs, "musicResponsiveListItemFlexColumnRenderer", "text", "runs") &&
            runs.ValueKind == JsonValueKind.Array &&
            runs.GetArrayLength() > 0 &&
            runs[0].TryNavigate(out var titleWatch, "navigationEndpoint", "watchEndpoint") &&
            ReadMusicVideoType(titleWatch) is { } fromTitle)
        {
            return fromTitle;
        }

        return item.TryNavigate(out var ownWatch, "navigationEndpoint", "watchEndpoint")
            ? ReadMusicVideoType(ownWatch)
            : null;
    }

    /// <summary><c>watchEndpointMusicSupportedConfigs.watchEndpointMusicConfig.musicVideoType</c> of a watch endpoint.</summary>
    public static string? ReadMusicVideoType(JsonElement watchEndpoint)
        => watchEndpoint.ValueKind == JsonValueKind.Object &&
           watchEndpoint.TryNavigate(out var type, "watchEndpointMusicSupportedConfigs", "watchEndpointMusicConfig", "musicVideoType") &&
           type.ValueKind == JsonValueKind.String &&
           type.AsStringOrNull() is { Length: > 0 } value
            ? value
            : null;

    public static string? ExtractSetVideoId(JsonElement item)
    {
        if (item.TryNavigate(out var setId, "playlistItemData", "playlistSetVideoId") &&
            setId.ValueKind == JsonValueKind.String)
        {
            return setId.AsStringOrNull();
        }

        if (item.TryNavigate(out var menuItems, "menu", "menuRenderer", "items") &&
            menuItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var mi in menuItems.EnumerateArray())
            {
                if (mi.TryNavigate(out var actions, "menuServiceItemRenderer", "serviceEndpoint", "playlistEditEndpoint", "actions") &&
                    actions.ValueKind == JsonValueKind.Array)
                {
                    foreach (var act in actions.EnumerateArray())
                    {
                        var candidate = act.GetStringOrNull("setVideoId");
                        if (!string.IsNullOrWhiteSpace(candidate))
                        {
                            return candidate;
                        }
                    }
                }
            }
        }

        return null;
    }

    public static bool? ExtractIsLiked(JsonElement item)
    {
        if (item.TryNavigate(out var topLevelButtons, "menu", "menuRenderer", "topLevelButtons") &&
            topLevelButtons.ValueKind == JsonValueKind.Array)
        {
            foreach (var btn in topLevelButtons.EnumerateArray())
            {
                if (btn.TryNavigate(out var status, "likeButtonRenderer", "likeStatus") &&
                    status.ValueKind == JsonValueKind.String)
                {
                    return string.Equals(status.AsStringOrNull(), "LIKE", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        if (item.TryNavigate(out var menuItems, "menu", "menuRenderer", "items") &&
            menuItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var mi in menuItems.EnumerateArray())
            {
                if (mi.TryGetProperty("toggleMenuServiceItemRenderer", out var toggle))
                {
                    if (toggle.TryNavigate(out var iconType, "defaultIcon", "iconType") &&
                        iconType.ValueKind == JsonValueKind.String)
                    {
                        var icon = iconType.AsStringOrNull();
                        var isToggled = toggle.GetBoolOrNull("isToggled");

                        // The default (untoggled) item of a liked track is "Remove from liked
                        // songs" (UNFAVORITE), often with isToggled false or missing; a not-liked
                        // track shows FAVORITE/LIKE and is liked only when toggled.
                        if (icon == "UNFAVORITE")
                        {
                            return !(isToggled ?? false);
                        }

                        if (icon is "FAVORITE" or "LIKE" && isToggled.HasValue)
                        {
                            return isToggled.Value;
                        }
                    }
                }
            }
        }

        return null;
    }

    /// <summary>True when the item's menu offers playlist edit/delete, i.e. the playlist is yours.</summary>
    public static bool HasOwnerMenu(JsonElement item)
        => item.TryGetProperty("menu", out var menu) && ContainsAnyKey(menu, "playlistEditEndpoint", "deletePlaylistEndpoint", depth: 0);

    private static bool ContainsAnyKey(JsonElement element, string first, string second, int depth)
    {
        if (depth > 12)
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals(first) || property.NameEquals(second) ||
                    ContainsAnyKey(property.Value, first, second, depth + 1))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                if (ContainsAnyKey(child, first, second, depth + 1))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// RD… ids are generated mixes/radios with no /browse page — except RDCLAK… curated playlists,
    /// which do have one.
    /// </summary>
    public static bool IsDynamicMixId(string? playlistId)
        => playlistId is { Length: > 2 } &&
           playlistId.StartsWith("RD", StringComparison.Ordinal) &&
           !playlistId.StartsWith("RDCLAK", StringComparison.Ordinal);

    private static string? ExtractBrowseId(JsonElement item, out string? pageType, out string? browseParams)
    {
        pageType = null;
        browseParams = null;

        if (item.TryNavigate(out var navBrowse, "navigationEndpoint", "browseEndpoint"))
        {
            var id = navBrowse.GetStringOrNull("browseId");
            if (!string.IsNullOrWhiteSpace(id))
            {
                browseParams = navBrowse.GetStringOrNull("params");
                pageType = navBrowse.TryNavigate(
                    out var pt,
                    "browseEndpointContextSupportedConfigs",
                    "browseEndpointContextMusicConfig",
                    "pageType")
                    ? pt.AsStringOrNull()
                    : null;
                return id;
            }
        }

        if (item.TryGetProperty("flexColumns", out var flexColumns) &&
            flexColumns.ValueKind == JsonValueKind.Array &&
            flexColumns.GetArrayLength() > 0 &&
            flexColumns[0].TryNavigate(out var runs, "musicResponsiveListItemFlexColumnRenderer", "text", "runs") &&
            runs.ValueKind == JsonValueKind.Array &&
            runs.GetArrayLength() > 0 &&
            runs[0].TryNavigate(out var runBrowse, "navigationEndpoint", "browseEndpoint"))
        {
            var id = runBrowse.GetStringOrNull("browseId");
            if (!string.IsNullOrWhiteSpace(id))
            {
                browseParams = runBrowse.GetStringOrNull("params");
                pageType = runBrowse.TryNavigate(
                    out var pt,
                    "browseEndpointContextSupportedConfigs",
                    "browseEndpointContextMusicConfig",
                    "pageType")
                    ? pt.AsStringOrNull()
                    : null;
                return id;
            }
        }

        return null;
    }

    private static string? ExtractOverlayPlaylistId(JsonElement item)
    {
        if (item.TryNavigate(
                out var pid,
                "overlay",
                "musicItemThumbnailOverlayRenderer",
                "content",
                "musicPlayButtonRenderer",
                "playNavigationEndpoint",
                "watchPlaylistEndpoint",
                "playlistId") &&
            pid.ValueKind == JsonValueKind.String)
        {
            return pid.AsStringOrNull();
        }

        if (item.TryNavigate(
                out var thumbPid,
                "thumbnailOverlay",
                "musicItemThumbnailOverlayRenderer",
                "content",
                "musicPlayButtonRenderer",
                "playNavigationEndpoint",
                "watchPlaylistEndpoint",
                "playlistId") &&
            thumbPid.ValueKind == JsonValueKind.String)
        {
            return thumbPid.AsStringOrNull();
        }

        return null;
    }

    public static void ParseMetadataRuns(
        JsonElement runs,
        List<ArtistRef> artists,
        ref AlbumRef? album,
        ref TimeSpan duration)
    {
        var fallbackTexts = new List<string>();
        foreach (var run in runs.EnumerateArray())
        {
            var text = run.GetStringOrNull("text")?.Trim();
            if (string.IsNullOrEmpty(text) || text is "•" or "&" or "," or "·")
            {
                continue;
            }

            if (run.TryNavigate(out var browseEndpoint, "navigationEndpoint", "browseEndpoint"))
            {
                var browseId = browseEndpoint.GetStringOrNull("browseId");
                var pageType = browseEndpoint.TryNavigate(
                    out var pt,
                    "browseEndpointContextSupportedConfigs",
                    "browseEndpointContextMusicConfig",
                    "pageType")
                    ? pt.AsStringOrNull()
                    : null;

                if (pageType == "MUSIC_PAGE_TYPE_ALBUM" ||
                    (browseId?.StartsWith("MPREb_", StringComparison.Ordinal) ?? false))
                {
                    album ??= new AlbumRef(text, browseId);
                    continue;
                }

                if (pageType is "MUSIC_PAGE_TYPE_ARTIST" or "MUSIC_PAGE_TYPE_USER_CHANNEL" or "MUSIC_PAGE_TYPE_LIBRARY_ARTIST" ||
                    (browseId?.StartsWith("UC", StringComparison.Ordinal) ?? false))
                {
                    artists.Add(new ArtistRef(text, browseId));
                    continue;
                }
            }

            var parsedDuration = JsonElementExtensions.ParseDurationText(text);
            if (parsedDuration > TimeSpan.Zero)
            {
                duration = parsedDuration;
                continue;
            }

            if (!text.Equals("Song", StringComparison.OrdinalIgnoreCase) &&
                !text.Equals("노래", StringComparison.OrdinalIgnoreCase) &&
                !text.Equals("Video", StringComparison.OrdinalIgnoreCase) &&
                !text.Equals("동영상", StringComparison.OrdinalIgnoreCase) &&
                !text.Equals("Album", StringComparison.OrdinalIgnoreCase) &&
                !text.Equals("앨범", StringComparison.OrdinalIgnoreCase) &&
                !text.Equals("Single", StringComparison.OrdinalIgnoreCase) &&
                !text.Equals("싱글", StringComparison.OrdinalIgnoreCase) &&
                !text.Equals("EP", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("plays", StringComparison.OrdinalIgnoreCase) &&
                !text.EndsWith(" views", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("조회수", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("재생", StringComparison.OrdinalIgnoreCase))
            {
                fallbackTexts.Add(text);
            }
        }

        if (artists.Count == 0 && fallbackTexts.Count > 0)
        {
            artists.Add(new ArtistRef(fallbackTexts[0]));
        }
    }
}
