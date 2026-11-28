using System.Text.Json;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsing;

namespace Boombox.InnerTube.Parsers;

public static class SearchParser
{
    public static IReadOnlyList<Track> ParseSongs(string rawJson)
    {
        var tracks = new List<Track>();
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return tracks;
        }

        using var doc = JsonDocument.Parse(rawJson);
        var seenVideoIds = new HashSet<string>(StringComparer.Ordinal);
        CollectMusicResponsiveItems(doc.RootElement, tracks, seenVideoIds);
        return tracks;
    }

    public static IReadOnlyList<string> ParseSuggestions(string rawJson)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return results;
        }

        using var doc = JsonDocument.Parse(rawJson);
        CollectSuggestions(doc.RootElement, results);
        return results;
    }

    private static void CollectSuggestions(JsonElement element, List<string> results)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("searchSuggestionRenderer", out var renderer) &&
                renderer.TryGetProperty("suggestion", out var suggestion))
            {
                var text = suggestion.GetRunsText();
                if (!string.IsNullOrWhiteSpace(text) && !results.Contains(text, StringComparer.OrdinalIgnoreCase))
                {
                    results.Add(text);
                }

                return;
            }

            foreach (var prop in element.EnumerateObject())
            {
                CollectSuggestions(prop.Value, results);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                CollectSuggestions(item, results);
            }
        }
    }

    private static void CollectMusicResponsiveItems(
        JsonElement element,
        List<Track> tracks,
        HashSet<string> seenVideoIds)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("musicResponsiveListItemRenderer", out var item) &&
                item.ValueKind == JsonValueKind.Object)
            {
                var track = TryParseTrack(item);
                if (track is not null && seenVideoIds.Add(track.VideoId))
                {
                    tracks.Add(track);
                }

                return;
            }

            foreach (var prop in element.EnumerateObject())
            {
                CollectMusicResponsiveItems(prop.Value, tracks, seenVideoIds);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                CollectMusicResponsiveItems(item, tracks, seenVideoIds);
            }
        }
    }

    private static Track? TryParseTrack(JsonElement item)
    {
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
                else if (colIndex == 1 &&
                         textObj.TryGetProperty("runs", out var runs) &&
                         runs.ValueKind == JsonValueKind.Array)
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

        string? thumbUrl = null;
        if (item.TryGetProperty("thumbnail", out var thumb))
        {
            thumbUrl = thumb.ExtractBestThumbnailUrl();
        }

        return new Track(
            VideoId: videoId,
            Title: title,
            Artists: artists,
            Album: album,
            Duration: duration,
            ThumbnailUrl: thumbUrl);
    }

    private static string? ExtractVideoId(JsonElement item)
    {
        if (item.TryNavigate(out var directId, "playlistItemData", "videoId") &&
            directId.ValueKind == JsonValueKind.String)
        {
            return directId.GetString();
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
            return overlayId.GetString();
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
            return navVid.GetString();
        }

        return null;
    }

    private static void ParseMetadataRuns(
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
                    ? pt.GetString()
                    : null;

                if (pageType == "MUSIC_PAGE_TYPE_ALBUM" ||
                    (browseId?.StartsWith("MPREb_", StringComparison.Ordinal) ?? false))
                {
                    album ??= new AlbumRef(text, browseId);
                    continue;
                }

                if (pageType is "MUSIC_PAGE_TYPE_ARTIST" or "MUSIC_PAGE_TYPE_USER_CHANNEL" ||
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

            // Skip type labels like "Song" / "노래" / "Video" / "동영상" or play counts.
            if (!text.Equals("Song", StringComparison.OrdinalIgnoreCase) &&
                !text.Equals("노래", StringComparison.OrdinalIgnoreCase) &&
                !text.Equals("Video", StringComparison.OrdinalIgnoreCase) &&
                !text.Equals("동영상", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("plays", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("조회수", StringComparison.OrdinalIgnoreCase))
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
