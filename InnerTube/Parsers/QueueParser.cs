using System.Text.Json;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsing;

namespace Boombox.InnerTube.Parsers;

/// <summary>
/// Parses /youtubei/v1/next and /youtubei/v1/music/get_queue responses into WatchNextQueueResult.
/// </summary>
public static class QueueParser
{
    public static WatchNextQueueResult ParseWatchNext(string rawJson)
    {
        var tracks = new List<Track>();
        string? playlistId = null;
        string? automixPlaylistId = null;
        string? automixParams = null;
        string? lyricsBrowseId = null;
        string? relatedBrowseId = null;
        string? continuation = null;

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new WatchNextQueueResult(tracks);
        }

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        // Continuation response
        if (root.TryNavigate(out var contPanel, "continuationContents", "playlistPanelContinuation"))
        {
            ParsePlaylistPanel(contPanel, tracks, ref playlistId, ref automixPlaylistId, ref automixParams, ref continuation);
            return new WatchNextQueueResult(tracks, playlistId, automixPlaylistId, automixParams, lyricsBrowseId, relatedBrowseId, continuation);
        }

        if (root.TryNavigate(
                out var tabs,
                "contents",
                "singleColumnMusicWatchNextResultsRenderer",
                "tabbedRenderer",
                "watchNextTabbedResultsRenderer",
                "tabs") &&
            tabs.ValueKind == JsonValueKind.Array)
        {
            var tabIdx = 0;
            foreach (var tab in tabs.EnumerateArray())
            {
                if (!tab.TryGetProperty("tabRenderer", out var tabRenderer))
                {
                    tabIdx++;
                    continue;
                }

                if (tabIdx == 0 &&
                    tabRenderer.TryNavigate(out var panel, "content", "musicQueueRenderer", "content", "playlistPanelRenderer"))
                {
                    ParsePlaylistPanel(panel, tracks, ref playlistId, ref automixPlaylistId, ref automixParams, ref continuation);
                }
                // Disabled tabs (no lyrics / no related content) still carry a browseId; ignore them.
                else if (tabRenderer.GetBoolOrNull("unselectable") != true &&
                         tabRenderer.TryNavigate(out var browseIdEl, "endpoint", "browseEndpoint", "browseId") &&
                         browseIdEl.ValueKind == JsonValueKind.String)
                {
                    var bid = browseIdEl.AsStringOrNull();
                    if (!string.IsNullOrWhiteSpace(bid))
                    {
                        if (bid.StartsWith("MPLYt_", StringComparison.Ordinal))
                        {
                            lyricsBrowseId = bid;
                        }
                        else if (bid.StartsWith("MPTRt_", StringComparison.Ordinal))
                        {
                            relatedBrowseId = bid;
                        }
                    }
                }

                tabIdx++;
            }
        }

        return new WatchNextQueueResult(
            Tracks: tracks,
            PlaylistId: playlistId,
            AutomixPlaylistId: automixPlaylistId,
            AutomixParams: automixParams,
            LyricsBrowseId: lyricsBrowseId,
            RelatedBrowseId: relatedBrowseId,
            ContinuationToken: continuation);
    }

    public static IReadOnlyList<Track> ParseGetQueue(string rawJson)
    {
        var tracks = new List<Track>();
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return tracks;
        }

        using var doc = JsonDocument.Parse(rawJson);
        if (doc.RootElement.TryGetProperty("queueDatas", out var queueDatas) &&
            queueDatas.ValueKind == JsonValueKind.Array)
        {
            foreach (var qd in queueDatas.EnumerateArray())
            {
                if (qd.TryNavigate(out var panelVideo, "content", "playlistPanelVideoRenderer"))
                {
                    var track = ParsePlaylistPanelVideo(panelVideo);
                    if (track is not null)
                    {
                        tracks.Add(track);
                    }
                }
            }
        }

        return tracks;
    }

    private static void ParsePlaylistPanel(
        JsonElement panel,
        List<Track> tracks,
        ref string? playlistId,
        ref string? automixPlaylistId,
        ref string? automixParams,
        ref string? continuation)
    {
        playlistId ??= panel.GetStringOrNull("playlistId");
        continuation ??= panel.ExtractContinuationToken();

        if (!panel.TryGetProperty("contents", out var contents) || contents.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var entry in contents.EnumerateArray())
        {
            if (entry.TryGetProperty("playlistPanelVideoRenderer", out var videoRenderer))
            {
                var track = ParsePlaylistPanelVideo(videoRenderer);
                if (track is not null)
                {
                    tracks.Add(track);
                }
            }
            else if (entry.TryGetProperty("playlistPanelVideoWrapperRenderer", out var wrapper) &&
                     wrapper.TryNavigate(out var primaryVideo, "primaryRenderer", "playlistPanelVideoRenderer"))
            {
                var track = ParsePlaylistPanelVideo(primaryVideo);
                if (track is not null)
                {
                    tracks.Add(track);
                }
            }
            else if (entry.TryNavigate(
                         out var automixWatch,
                         "automixPreviewVideoRenderer",
                         "content",
                         "automixPlaylistVideoRenderer",
                         "navigationEndpoint",
                         "watchPlaylistEndpoint"))
            {
                automixPlaylistId = automixWatch.GetStringOrNull("playlistId");
                automixParams = automixWatch.GetStringOrNull("params");
            }
        }
    }

    private static Track? ParsePlaylistPanelVideo(JsonElement renderer)
    {
        var videoId = renderer.GetStringOrNull("videoId");
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return null;
        }

        var title = renderer.TryGetProperty("title", out var t) ? t.GetRunsText() : null;
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var artists = new List<ArtistRef>();
        AlbumRef? album = null;
        var duration = renderer.TryGetProperty("lengthText", out var len)
            ? JsonElementExtensions.ParseDurationText(len.GetRunsText())
            : TimeSpan.Zero;

        if (renderer.TryNavigate(out var longBylineRuns, "longBylineText", "runs") &&
            longBylineRuns.ValueKind == JsonValueKind.Array)
        {
            RendererParsers.ParseMetadataRuns(longBylineRuns, artists, ref album, ref duration);
        }
        else if (renderer.TryGetProperty("shortBylineText", out var shortByline))
        {
            var artistText = shortByline.GetRunsText();
            if (!string.IsNullOrWhiteSpace(artistText))
            {
                artists.Add(new ArtistRef(artistText));
            }
        }

        string? thumbUrl = null;
        if (renderer.TryGetProperty("thumbnail", out var th))
        {
            thumbUrl = JsonElementExtensions.NormalizeThumbnailUrl(th.ExtractBestThumbnailUrl(), 256);
        }

        var setVideoId = renderer.GetStringOrNull("playlistSetVideoId");
        var isLiked = RendererParsers.ExtractIsLiked(renderer) ?? false;

        return new Track(
            VideoId: videoId,
            Title: title,
            Artists: artists,
            Album: album,
            Duration: duration,
            ThumbnailUrl: thumbUrl,
            IsLiked: isLiked,
            SetVideoId: setVideoId);
    }
}
