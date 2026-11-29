using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Boombox.InnerTube.Lyrics;

/// <summary>Where a cached lyrics entry came from (lyrics_cache.source).</summary>
public static class LyricsSource
{
    public const string YtmSynced = "ytm_synced";
    public const string LrcLibSynced = "lrclib_synced";
    public const string YtmPlain = "ytm_plain";
    public const string LrcLibPlain = "lrclib_plain";
    public const string Instrumental = "instrumental";
    public const string None = "none";

    /// <summary>TTL policy from 01-innertube-api.md §2.3: synced/instrumental 90 days, plain 14, none 7.</summary>
    public static TimeSpan GetTimeToLive(string source) => source switch
    {
        YtmSynced or LrcLibSynced or Instrumental => TimeSpan.FromDays(90),
        YtmPlain or LrcLibPlain => TimeSpan.FromDays(14),
        _ => TimeSpan.FromDays(7)
    };

    public static bool IsSynced(string source) => source is YtmSynced or LrcLibSynced;
}

/// <summary>LRCLIB <c>/api/get</c> and <c>/api/search</c> record.</summary>
public sealed record LrcLibRecord(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("trackName")] string? TrackName,
    [property: JsonPropertyName("artistName")] string? ArtistName,
    [property: JsonPropertyName("albumName")] string? AlbumName,
    [property: JsonPropertyName("duration")] double? Duration,
    [property: JsonPropertyName("instrumental")] bool Instrumental,
    [property: JsonPropertyName("plainLyrics")] string? PlainLyrics,
    [property: JsonPropertyName("syncedLyrics")] string? SyncedLyrics);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(LrcLibRecord))]
[JsonSerializable(typeof(List<LrcLibRecord>))]
internal sealed partial class LyricsJsonContext : JsonSerializerContext;

/// <summary>Title cleanup and candidate choice for the LRCLIB fallback (01-innertube-api.md §2.3, step 2-B).</summary>
public static partial class LyricsMatching
{
    public const double SearchDurationToleranceSeconds = 3.0;

    // A bracketed group that only carries release/version noise: (Official Audio), [Remastered 2023], (feat. X), (MV) …
    [GeneratedRegex(
        @"\s*[\(\[]\s*(?:official|audio|video|lyrics?|lyric video|visuali[sz]er|m/?v|remaster(?:ed)?|feat\.?|ft\.?|prod\.?|with)\b[^\)\]]*[\)\]]",
        RegexOptions.IgnoreCase)]
    private static partial Regex NoiseGroup();

    // Trailing " - Single", " - EP", " - Remastered 2011", " - Radio Edit".
    [GeneratedRegex(@"\s+-\s+(?:single|ep|remaster(?:ed)?(?:\s+\d{4})?|\d{4}\s+remaster(?:ed)?|radio edit)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex NoiseSuffix();

    // Unbracketed "feat. X" / "ft. X" at the end.
    [GeneratedRegex(@"\s+(?:feat\.?|ft\.?)\s+.+$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingFeature();

    public static string CleanTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var cleaned = NoiseGroup().Replace(title, string.Empty);
        cleaned = NoiseSuffix().Replace(cleaned, string.Empty);
        cleaned = TrailingFeature().Replace(cleaned, string.Empty);
        cleaned = cleaned.Trim();
        return cleaned.Length > 0 ? cleaned : title.Trim();
    }

    /// <summary>
    /// Best synced candidate whose duration is within tolerance (or any synced one when the track's
    /// duration is unknown), nearest duration first; LRCLIB ordering breaks ties.
    /// </summary>
    public static LrcLibRecord? SelectSyncedCandidate(IReadOnlyList<LrcLibRecord> candidates, double? trackDurationSeconds)
    {
        LrcLibRecord? best = null;
        var bestDelta = double.MaxValue;
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.SyncedLyrics))
            {
                continue;
            }

            var delta = trackDurationSeconds is { } duration && duration > 0 && candidate.Duration is { } candidateDuration
                ? Math.Abs(candidateDuration - duration)
                : trackDurationSeconds is > 0 ? double.MaxValue : 0;

            if (trackDurationSeconds is > 0 && delta > SearchDurationToleranceSeconds)
            {
                continue;
            }

            if (delta < bestDelta)
            {
                best = candidate;
                bestDelta = delta;
            }
        }

        return best;
    }

    /// <summary>Plain-text fallback from search results, with the same duration filter.</summary>
    public static LrcLibRecord? SelectPlainCandidate(IReadOnlyList<LrcLibRecord> candidates, double? trackDurationSeconds)
        => candidates.FirstOrDefault(c =>
            (c.Instrumental || !string.IsNullOrWhiteSpace(c.PlainLyrics)) &&
            (trackDurationSeconds is not > 0 ||
             (c.Duration is { } d && Math.Abs(d - trackDurationSeconds.Value) <= SearchDurationToleranceSeconds)));
}
