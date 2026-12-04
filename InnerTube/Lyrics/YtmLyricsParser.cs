using System.Globalization;
using System.Text;
using System.Text.Json;
using Boombox.Core.Models;

namespace Boombox.InnerTube.Lyrics;

public sealed record YtmLyricsResult(
    IReadOnlyList<SyncedLyricLine> SyncedLines,
    string? PlainText,
    string? Attribution)
{
    public static YtmLyricsResult Empty { get; } = new([], null, null);
    public bool HasSynced => SyncedLines.Count > 0;
    public bool HasPlain => !string.IsNullOrWhiteSpace(PlainText);
}

/// <summary>
/// Parses the YouTube Music lyrics tab (<c>browse</c> with <c>MPLYt_…</c>), 01-innertube-api.md §2.3:
/// <c>timedLyricsModel.lyricsData.timedLyricsData[]</c> for time-synced lines, otherwise
/// <c>musicDescriptionShelfRenderer</c> for plain text plus its source footer. The response shape
/// varies by client and experiment, so both are located by name rather than a fixed path.
/// </summary>
public static class YtmLyricsParser
{
    private const int MaxSearchDepth = 24;

    public static YtmLyricsResult Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            IReadOnlyList<SyncedLyricLine> synced = [];
            string? timedSource = null;
            if (FindProperty(root, "timedLyricsModel", 0) is { } timed)
            {
                synced = ParseTimed(timed);
                timedSource = ReadSourceMessage(timed);
            }

            string? plain = null;
            string? attribution = null;
            if (FindProperty(root, "musicDescriptionShelfRenderer", 0) is { } shelf)
            {
                plain = JoinRuns(shelf, "description");
                attribution = JoinRuns(shelf, "footer");
            }

            // Synced lyrics carry their provider in lyricsData.sourceMessage; there is often no shelf footer then.
            if (string.IsNullOrWhiteSpace(attribution))
            {
                attribution = timedSource;
            }

            return new YtmLyricsResult(synced, Normalize(plain), ProviderName(Normalize(attribution)));
        }
        catch (JsonException)
        {
            return YtmLyricsResult.Empty;
        }
    }

    private static IReadOnlyList<SyncedLyricLine> ParseTimed(JsonElement timedModel)
    {
        if (!timedModel.TryGetProperty("lyricsData", out var data) ||
            !data.TryGetProperty("timedLyricsData", out var lines) ||
            lines.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<SyncedLyricLine>();
        foreach (var line in lines.EnumerateArray())
        {
            if (!line.TryGetProperty("cueRange", out var cue) ||
                !cue.TryGetProperty("startTimeMilliseconds", out var startEl) ||
                ReadMilliseconds(startEl) is not { } startMs)
            {
                continue;
            }

            var text = line.TryGetProperty("lyricLine", out var textEl) && textEl.ValueKind == JsonValueKind.String
                ? textEl.GetString() ?? string.Empty
                : string.Empty;
            result.Add(new SyncedLyricLine(TimeSpan.FromMilliseconds(startMs), text.Trim()));
        }

        return result.OrderBy(l => l.Timestamp).ToArray();
    }

    /// <summary><c>lyricsData.sourceMessage</c>: a plain string ("Source: LyricFind") or a runs object.</summary>
    private static string? ReadSourceMessage(JsonElement timedModel)
    {
        if (!timedModel.TryGetProperty("lyricsData", out var data) ||
            !data.TryGetProperty("sourceMessage", out var message))
        {
            return null;
        }

        return message.ValueKind switch
        {
            JsonValueKind.String => message.GetString(),
            JsonValueKind.Object when message.TryGetProperty("runs", out _) => JoinRuns(data, "sourceMessage"),
            JsonValueKind.Object when message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String => content.GetString(),
            _ => null
        };
    }

    private static long? ReadMilliseconds(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number when element.TryGetInt64(out var n) => n,
        JsonValueKind.String when long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) => s,
        _ => null
    };

    private static string? JoinRuns(JsonElement owner, string property)
    {
        if (!owner.TryGetProperty(property, out var textObj) ||
            !textObj.TryGetProperty("runs", out var runs) ||
            runs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var run in runs.EnumerateArray())
        {
            if (run.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
            {
                sb.Append(t.GetString());
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// The provider from a footer like "Source: Musixmatch" or "출처: LyricFind" (in YouTube's
    /// language), since the app adds its own localized "Source:" label.
    /// </summary>
    internal static string? ProviderName(string? footer)
    {
        if (footer is null)
        {
            return null;
        }

        var colon = footer.IndexOf(':');
        return colon is > 0 and <= 20 && colon < footer.Length - 1 && !footer.Contains('\n')
            ? footer[(colon + 1)..].Trim()
            : footer;
    }

    private static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
    }

    /// <summary>Depth-limited search for the first object property with this name.</summary>
    private static JsonElement? FindProperty(JsonElement element, string name, int depth)
    {
        if (depth > MaxSearchDepth)
        {
            return null;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals(name) && property.Value.ValueKind == JsonValueKind.Object)
                    {
                        return property.Value;
                    }
                }

                foreach (var property in element.EnumerateObject())
                {
                    if (FindProperty(property.Value, name, depth + 1) is { } found)
                    {
                        return found;
                    }
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (FindProperty(item, name, depth + 1) is { } found)
                    {
                        return found;
                    }
                }

                break;
        }

        return null;
    }
}
