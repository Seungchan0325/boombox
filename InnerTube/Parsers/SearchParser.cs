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

    /// <summary>
    /// All suggestion kinds from music/get_search_suggestions: search history (with its removal
    /// token), plain text completions, and entity rows (songs/artists/albums).
    /// </summary>
    public static IReadOnlyList<SearchSuggestion> ParseSuggestionItems(string rawJson)
    {
        var results = new List<SearchSuggestion>();
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return results;
        }

        using var doc = JsonDocument.Parse(rawJson);
        CollectSuggestionItems(doc.RootElement, results, depth: 0);
        return results;
    }

    private static void CollectSuggestionItems(JsonElement element, List<SearchSuggestion> results, int depth)
    {
        if (depth > 20)
        {
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                CollectSuggestionItems(child, results, depth + 1);
            }

            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (element.TryGetProperty("historySuggestionRenderer", out var history))
        {
            if (ReadTextSuggestion(history) is { } text)
            {
                var token = history.TryNavigate(out var t, "serviceEndpoint", "feedbackEndpoint", "feedbackToken")
                    ? t.AsStringOrNull()
                    : null;
                AddUnique(results, new SearchSuggestion(SearchSuggestionKind.History, text.Text, text.Query, token));
            }

            return;
        }

        if (element.TryGetProperty("searchSuggestionRenderer", out var suggestion))
        {
            if (ReadTextSuggestion(suggestion) is { } text)
            {
                AddUnique(results, new SearchSuggestion(SearchSuggestionKind.Text, text.Text, text.Query));
            }

            return;
        }

        if (element.TryGetProperty("musicResponsiveListItemRenderer", out var row))
        {
            if (RendererParsers.ParseResponsiveBrowseItem(row) is { } item)
            {
                results.Add(new SearchSuggestion(SearchSuggestionKind.Entity, item.Title, Item: item));
            }

            return;
        }

        foreach (var property in element.EnumerateObject())
        {
            CollectSuggestionItems(property.Value, results, depth + 1);
        }
    }

    private static (string Text, string Query)? ReadTextSuggestion(JsonElement renderer)
    {
        var text = renderer.TryGetProperty("suggestion", out var s) ? s.GetRunsText() : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var query = renderer.TryNavigate(out var q, "navigationEndpoint", "searchEndpoint", "query")
            ? q.AsStringOrNull()
            : null;
        return (text, string.IsNullOrWhiteSpace(query) ? text : query);
    }

    private static void AddUnique(List<SearchSuggestion> results, SearchSuggestion suggestion)
    {
        // History and completions often repeat the same text; keep the first (history wins).
        if (results.All(r => r.Kind == SearchSuggestionKind.Entity ||
                             !string.Equals(r.Text, suggestion.Text, StringComparison.OrdinalIgnoreCase)))
        {
            results.Add(suggestion);
        }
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
