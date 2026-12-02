using System.Collections.Concurrent;
using System.Text.Json;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Storage;

namespace Boombox.InnerTube.Lyrics;

/// <summary>
/// Lyrics pipeline from 01-innertube-api.md §2.3: SQLite cache → YouTube Music lyrics tab
/// (time-synced if offered) → LRCLIB exact match → LRCLIB search → plain text → negative cache.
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
        var now = DateTimeOffset.UtcNow;
        if (_cache.TryGet(track.VideoId) is { } cached && !cached.IsExpired(now))
        {
            PerfLog.Write("Lyrics", $"{track.VideoId} cache hit ({cached.Source})");
            return cached.ToDocument();
        }

        var perfStart = PerfLog.Start();

        var providerFailures = 0;
        Exception? lastError = null;

        // 1. YouTube Music lyrics tab.
        var ytm = YtmLyricsResult.Empty;
        try
        {
            ytm = await FetchYtmLyricsAsync(track.VideoId, cancellationToken).ConfigureAwait(false);
            PerfLog.Write("Lyrics", $"{track.VideoId} YTM +{PerfLog.Ms(perfStart)}ms (synced={ytm.HasSynced}, plain={ytm.HasPlain})");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            providerFailures++;
            lastError = ex;
            DiagLog.Write("Lyrics", $"YTM lyrics failed for {track.VideoId}: {ex.Message}");
        }

        if (ytm.HasSynced)
        {
            return Store(track.VideoId, LyricsSource.YtmSynced, LrcParser.ToLrc(ytm.SyncedLines), ytm.PlainText, ytm.Attribution);
        }

        // 2. LRCLIB.
        LrcLibRecord? lrcPlain = null;
        try
        {
            var artist = track.Artists.FirstOrDefault()?.Name ?? string.Empty;
            var durationSeconds = track.Duration > TimeSpan.Zero ? track.Duration.TotalSeconds : (double?)null;

            if (!string.IsNullOrWhiteSpace(artist) && durationSeconds is { } seconds)
            {
                var exact = await _lrcLib.GetAsync(track.Title, artist, track.Album?.Title, (int)Math.Round(seconds), cancellationToken).ConfigureAwait(false);
                if (exact is { Instrumental: true })
                {
                    return Store(track.VideoId, LyricsSource.Instrumental, null, null, "LRCLIB");
                }

                if (!string.IsNullOrWhiteSpace(exact?.SyncedLyrics))
                {
                    return Store(track.VideoId, LyricsSource.LrcLibSynced, exact.SyncedLyrics, exact.PlainLyrics, "LRCLIB");
                }

                lrcPlain = exact is not null && !string.IsNullOrWhiteSpace(exact.PlainLyrics) ? exact : null;
            }

            var cleanTitle = LyricsMatching.CleanTitle(track.Title);
            if (!string.IsNullOrWhiteSpace(cleanTitle))
            {
                var candidates = await _lrcLib.SearchAsync(cleanTitle, artist, cancellationToken).ConfigureAwait(false);
                if (LyricsMatching.SelectSyncedCandidate(candidates, durationSeconds) is { } synced)
                {
                    return Store(track.VideoId, LyricsSource.LrcLibSynced, synced.SyncedLyrics, synced.PlainLyrics, "LRCLIB");
                }

                lrcPlain ??= LyricsMatching.SelectPlainCandidate(candidates, durationSeconds);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            providerFailures++;
            lastError = ex;
            DiagLog.Write("Lyrics", $"LRCLIB failed for {track.VideoId}: {ex.Message}");
        }
        finally
        {
            // Also on the early returns above (synced or instrumental from LRCLIB).
            PerfLog.Write("Lyrics", $"{track.VideoId} LRCLIB done +{PerfLog.Ms(perfStart)}ms");
        }

        // 3. Plain text, instrumental, or nothing.
        if (ytm.HasPlain)
        {
            return Store(track.VideoId, LyricsSource.YtmPlain, null, ytm.PlainText, ytm.Attribution);
        }

        if (lrcPlain is { Instrumental: true })
        {
            return Store(track.VideoId, LyricsSource.Instrumental, null, null, "LRCLIB");
        }

        if (lrcPlain is not null)
        {
            return Store(track.VideoId, LyricsSource.LrcLibPlain, null, lrcPlain.PlainLyrics, "LRCLIB");
        }

        if (providerFailures > 0 && lastError is not null)
        {
            // Don't cache "no lyrics" because of a network problem; let the caller show an error and retry.
            throw new LyricsLookupException("Lyrics providers could not be reached.", lastError);
        }

        Store(track.VideoId, LyricsSource.None, null, null, null);
        return null;
    }

    private async Task<YtmLyricsResult> FetchYtmLyricsAsync(string videoId, CancellationToken cancellationToken)
    {
        var next = await _innerTube.GetWatchNextQueueAsync(videoId, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(next.LyricsBrowseId))
        {
            return YtmLyricsResult.Empty;
        }

        var context = _innerTube.BuildContext();
        var body = JsonSerializer.Serialize(new BrowseRequest(context, BrowseId: next.LyricsBrowseId), InnerTubeJsonContext.Default.BrowseRequest);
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

public sealed class LyricsLookupException(string message, Exception inner) : Exception(message, inner);
