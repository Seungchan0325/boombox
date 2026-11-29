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
                // Same row parser as browse/library rows (album links, hi-res thumbnails, liked state).
                var track = RendererParsers.ParseResponsiveTrack(item);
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
}
