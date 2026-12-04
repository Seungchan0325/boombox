using System.Collections.Concurrent;
using System.Text.Json;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Storage;

namespace Boombox.InnerTube.Lyrics;

/// <summary>
/// Lyrics pipeline from 01-innertube-api.md §2.3: SQLite cache, then YouTube Music's lyrics tab and
/// LRCLIB (exact match, then search) as picked by <see cref="LyricsPipeline"/>, then a negative cache.
/// Concurrent requests for the same video share one lookup.
/// </summary>
public sealed class CompositeLyricsService : ILyricsService
{
    private readonly InnerTubeClient _innerTube;
    private readonly LrcLibClient _lrcLib;
    private readonly LyricsCacheRepository _cache;
    private readonly ConcurrentDictionary<string, Lazy<Task<LyricsDocument?>>> _inFlight = new(StringComparer.Ordinal);

    public CompositeLyricsService(InnerTubeClient innerTube, LrcLibClient lrcLib, LyricsCacheRepository cache)
    {
        _innerTube = innerTube;
        _lrcLib = lrcLib;
        _cache = cache;
    }

    public Task<LyricsDocument?> GetLyricsAsync(Track track, CancellationToken cancellationToken = default)
    {
        var lazy = _inFlight.GetOrAdd(
            track.VideoId,
            _ => new Lazy<Task<LyricsDocument?>>(() => LoadAndForgetAsync(track)));
        return lazy.Value.WaitAsync(cancellationToken);
    }

    /// <summary>Forgets a cached "no lyrics" answer (user pressed retry).</summary>
    public void InvalidateNegativeCache(string videoId)
    {
        if (_cache.TryGet(videoId) is { Source: LyricsSource.None })
        {
            _cache.Remove(videoId);
        }
    }

    private async Task<LyricsDocument?> LoadAndForgetAsync(Track track)
    {
        try
        {
            // Lookups are not cancelled by a caller that moves on: the result still fills the cache.
            return await LoadAsync(track, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(track.VideoId, out _);
        }
    }

    private async Task<LyricsDocument?> LoadAsync(Track track, CancellationToken cancellationToken)
    {
        // One /next answer serves both the video's type and YTM's lyrics tab.
        Task<WatchNextQueueResult>? next = null;
        Task<WatchNextQueueResult> Next() => next ??= GetNextAsync(track.VideoId, cancellationToken);

        var now = DateTimeOffset.UtcNow;
        if (_cache.TryGet(track.VideoId) is { } cached && !cached.IsExpired(now))
        {
            // Synced lines saved for a music video before videos were told apart were timed for
            // the album audio: look again instead of showing them for up to 90 days.
            if (!LyricsSource.NeedsRecheck(cached.Source, await IsNotSongAudioAsync(track, Next).ConfigureAwait(false)))
            {
                PerfLog.Write("Lyrics", $"{track.VideoId} cache hit ({cached.Source})");
                return cached.ToDocument();
            }

            DiagLog.Write("Lyrics", $"{track.VideoId}: cached {cached.Source} dropped (not song audio)");
        }

        var syncedAllowed = !await IsNotSongAudioAsync(track, Next).ConfigureAwait(false);
        if (!syncedAllowed)
        {
            PerfLog.Write("Lyrics", $"{track.VideoId} plain only ({track.MusicVideoType ?? "type from /next"})");
        }

        var perfStart = PerfLog.Start();
        var choice = await LyricsPipeline.RunAsync(
            async ct =>
            {
                var ytm = await FetchYtmLyricsAsync(track.VideoId, Next, ct).ConfigureAwait(false);
                PerfLog.Write("Lyrics", $"{track.VideoId} YTM +{PerfLog.Ms(perfStart)}ms (synced={ytm.HasSynced}, plain={ytm.HasPlain})");
                return ytm;
            },
            async ct =>
            {
                try
                {
                    return await FetchLrcLibAsync(track, syncedAllowed, ct).ConfigureAwait(false);
                }
                finally
                {
                    PerfLog.Write("Lyrics", $"{track.VideoId} LRCLIB done +{PerfLog.Ms(perfStart)}ms");
                }
            },
            LyricsPipeline.DefaultHedgeDelay,
            message => PerfLog.Write("Lyrics", $"{track.VideoId} {message} +{PerfLog.Ms(perfStart)}ms"),
            cancellationToken,
            syncedAllowed).ConfigureAwait(false);

        var document = Store(track.VideoId, choice.Source, choice.SyncedLrc, choice.PlainText, choice.Attribution);
        return choice.Source == LyricsSource.None ? null : document;
    }

    /// <summary>
    /// The track's <c>musicVideoType</c> says it isn't the song's audio. Read from the track, else
    /// from /next's row for the video (tracks restored from before the type was saved). Unknown → false.
    /// </summary>
    private static async Task<bool> IsNotSongAudioAsync(Track track, Func<Task<WatchNextQueueResult>> next)
    {
        if (track.MusicVideoType is { Length: > 0 } known)
        {
            return MusicVideoTypes.IsNotSongAudio(known);
        }

        try
        {
            var result = await next().ConfigureAwait(false);
            var type = result.Tracks.FirstOrDefault(t => string.Equals(t.VideoId, track.VideoId, StringComparison.Ordinal))?.MusicVideoType;
            return MusicVideoTypes.IsNotSongAudio(type);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // YTM's own fetch reports the failure; the type stays unknown.
            return false;
        }
    }

    private async Task<WatchNextQueueResult> GetNextAsync(string videoId, CancellationToken cancellationToken)
    {
        // The queue usually asked /next for this song moments ago; use its answer instead of asking again.
        if (await _innerTube.TryGetRecentNextAsync(videoId).ConfigureAwait(false) is { } recent)
        {
            PerfLog.Write("Lyrics", $"{videoId} reused /next");
            return recent;
        }

        return await _innerTube.GetWatchNextQueueAsync(videoId, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<LrcLibOutcome> FetchLrcLibAsync(Track track, bool syncedAllowed, CancellationToken cancellationToken)
    {
        LrcLibRecord? plain = null;
        var artist = track.Artists.FirstOrDefault()?.Name ?? string.Empty;
        var durationSeconds = track.Duration > TimeSpan.Zero ? track.Duration.TotalSeconds : (double?)null;

        if (!string.IsNullOrWhiteSpace(artist) && durationSeconds is { } seconds)
        {
            var exact = await _lrcLib.GetAsync(track.Title, artist, track.Album?.Title, (int)Math.Round(seconds), cancellationToken).ConfigureAwait(false);
            if (exact is { Instrumental: true })
            {
                return new LrcLibOutcome(null, null, Instrumental: true);
            }

            if (syncedAllowed &&
                !string.IsNullOrWhiteSpace(exact?.SyncedLyrics) &&
                LyricsMatching.HasPlausibleTiming(exact, seconds))
            {
                return new LrcLibOutcome(exact, null, false);
            }

            // A video (or implausible timing) still gets the match's plain text.
            plain = exact is not null && !string.IsNullOrWhiteSpace(exact.PlainLyrics) ? exact : null;
        }

        var cleanTitle = LyricsMatching.CleanTitle(track.Title);
        if (plain is null || syncedAllowed)
        {
            if (!string.IsNullOrWhiteSpace(cleanTitle))
            {
                var candidates = await _lrcLib.SearchAsync(cleanTitle, artist, cancellationToken).ConfigureAwait(false);
                if (!syncedAllowed)
                {
                    plain ??= LyricsMatching.SelectPlainCandidateForVideo(candidates, durationSeconds);
                }
                else if (LyricsMatching.SelectSyncedCandidate(candidates, durationSeconds) is { } synced)
                {
                    return new LrcLibOutcome(synced, null, false);
                }
                else
                {
                    plain ??= LyricsMatching.SelectPlainCandidate(candidates, durationSeconds);
                }
            }
        }

        return new LrcLibOutcome(null, plain, false);
    }

    private async Task<YtmLyricsResult> FetchYtmLyricsAsync(
        string videoId,
        Func<Task<WatchNextQueueResult>> next,
        CancellationToken cancellationToken)
    {
        var browseId = (await next().WaitAsync(cancellationToken).ConfigureAwait(false)).LyricsBrowseId;
        if (string.IsNullOrWhiteSpace(browseId))
        {
            return YtmLyricsResult.Empty;
        }

        var context = _innerTube.BuildContext();
        var body = JsonSerializer.Serialize(new BrowseRequest(context, BrowseId: browseId), InnerTubeJsonContext.Default.BrowseRequest);
        var raw = await _innerTube.PostSerializedAsync("browse", body, context, cancellationToken).ConfigureAwait(false);
        return YtmLyricsParser.Parse(raw);
    }

    private LyricsDocument? Store(string videoId, string source, string? syncedLrc, string? plainText, string? attribution)
    {
        DiagLog.Write("Lyrics", $"{videoId}: {source}");
        PerfLog.Write("Lyrics", $"{videoId} result {source}");
        return _cache.Save(videoId, source, syncedLrc, plainText, attribution, DateTimeOffset.UtcNow).ToDocument();
    }
}
