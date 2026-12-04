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

    /// <summary>
    /// A cached synced entry is looked up again when the track turns out not to be song audio (a
    /// music video): its lines were timed for the album audio, see <see cref="LyricsPipeline"/>.
    /// </summary>
    public static bool NeedsRecheck(string cachedSource, bool isNotSongAudio)
        => isNotSongAudio && IsSynced(cachedSource);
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
    /// Synced lines are rejected when their last stamp can't belong to a recording of the claimed
    /// length: later than it (beyond this slack), or ending more than <see cref="MaxSilentTailSeconds"/>
    /// before 80 % of it. Catches entries whose timings were copied from another version.
    /// </summary>
    public const double LastStampSlackSeconds = 1.0;

    public const double MaxSilentTailSeconds = 25.0;

    /// <summary>
    /// Best synced candidate whose duration is within tolerance, nearest duration first; LRCLIB
    /// ordering breaks ties. A search match is never accepted when the track's duration is unknown:
    /// nothing would tell a different version (or a different song) apart.
    /// </summary>
    public static LrcLibRecord? SelectSyncedCandidate(IReadOnlyList<LrcLibRecord> candidates, double? trackDurationSeconds)
    {
        if (trackDurationSeconds is not > 0)
        {
            return null;
        }

        var duration = trackDurationSeconds.Value;
        LrcLibRecord? best = null;
        var bestDelta = double.MaxValue;
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.SyncedLyrics) || candidate.Duration is not { } candidateDuration)
            {
                continue;
            }

            var delta = Math.Abs(candidateDuration - duration);
            if (delta > SearchDurationToleranceSeconds || !HasPlausibleTiming(candidate, duration))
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

    /// <summary>
    /// False when the candidate's last synced stamp is far from its claimed duration (the track's
    /// when the entry has none); see <see cref="MaxSilentTailSeconds"/>. True when there is no
    /// duration to compare with.
    /// </summary>
    public static bool HasPlausibleTiming(LrcLibRecord candidate, double? trackDurationSeconds)
    {
        var lines = LrcParser.Parse(candidate.SyncedLyrics);
        if (lines.Count == 0)
        {
            return false;
        }

        var duration = candidate.Duration is > 0 ? candidate.Duration.Value : trackDurationSeconds ?? 0;
        if (duration <= 0)
        {
            return true;
        }

        var last = lines[^1].Timestamp.TotalSeconds;
        return last <= duration + LastStampSlackSeconds &&
               last + MaxSilentTailSeconds >= duration * 0.8;
    }

    /// <summary>Plain-text fallback from search results, with the same duration filter.</summary>
    public static LrcLibRecord? SelectPlainCandidate(IReadOnlyList<LrcLibRecord> candidates, double? trackDurationSeconds)
        => candidates.FirstOrDefault(c =>
            (c.Instrumental || !string.IsNullOrWhiteSpace(c.PlainLyrics)) &&
            (trackDurationSeconds is not > 0 ||
             (c.Duration is { } d && Math.Abs(d - trackDurationSeconds.Value) <= SearchDurationToleranceSeconds)));

    /// <summary>
    /// Plain text for a music video: the song sits inside the video, which can be longer by an
    /// intro or outro, so take the entry nearest the video's length that is not longer than it
    /// (and at least half of it). Any entry with text when the video's length is unknown.
    /// </summary>
    public static LrcLibRecord? SelectPlainCandidateForVideo(IReadOnlyList<LrcLibRecord> candidates, double? videoDurationSeconds)
    {
        LrcLibRecord? best = null;
        var bestDelta = double.MaxValue;
        foreach (var candidate in candidates)
        {
            if (candidate.Instrumental || string.IsNullOrWhiteSpace(candidate.PlainLyrics))
            {
                continue;
            }

            if (videoDurationSeconds is not > 0)
            {
                return candidate;
            }

            var video = videoDurationSeconds.Value;
            if (candidate.Duration is not { } d || d > video + SearchDurationToleranceSeconds || d < video * 0.5)
            {
                continue;
            }

            var delta = Math.Abs(video - d);
            if (delta < bestDelta)
            {
                best = candidate;
                bestDelta = delta;
            }
        }

        return best;
    }
}
