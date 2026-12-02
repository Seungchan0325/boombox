namespace Boombox.InnerTube.Lyrics;

/// <summary>What LRCLIB found for a track (exact match first, then search).</summary>
public sealed record LrcLibOutcome(LrcLibRecord? Synced, LrcLibRecord? Plain, bool Instrumental)
{
    public static LrcLibOutcome Empty { get; } = new(null, null, false);
}

/// <summary>The lyrics picked for a track; <see cref="LyricsSource.None"/> when there are none.</summary>
public sealed record LyricsChoice(string Source, string? SyncedLrc, string? PlainText, string? Attribution);

public sealed class LyricsLookupException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Picks lyrics from YouTube Music and LRCLIB in this order: YTM synced, LRCLIB instrumental,
/// LRCLIB synced, YTM plain, LRCLIB plain, nothing.
/// <para>
/// YTM is asked first. If it hasn't returned synced lines after <c>hedgeDelay</c>, LRCLIB is asked
/// at the same time instead of after it, so a slow or empty YTM answer no longer adds up with
/// LRCLIB's time. LRCLIB's answer is dropped (and its request cancelled) when YTM then brings
/// synced lines.
/// </para>
/// </summary>
public static class LyricsPipeline
{
    // YTM's two requests (/next, browse) took 800-1,200 ms in measurements, and most songs there
    // had only plain text, so waiting longer just adds up the two providers' times.
    public static readonly TimeSpan DefaultHedgeDelay = TimeSpan.FromMilliseconds(300);

    public static async Task<LyricsChoice> RunAsync(
        Func<CancellationToken, Task<YtmLyricsResult>> fetchYtm,
        Func<CancellationToken, Task<LrcLibOutcome>> fetchLrcLib,
        TimeSpan hedgeDelay,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var ytmTask = fetchYtm(cancellationToken);
        using var lrcCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<LrcLibOutcome>? lrcTask = null;

        // Wait for YTM up to the hedge delay; a synced answer in time means LRCLIB is never asked.
        await Task.WhenAny(ytmTask, Task.Delay(hedgeDelay, cancellationToken)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!(ytmTask.IsCompletedSuccessfully && ytmTask.Result.HasSynced))
        {
            log?.Invoke(ytmTask.IsCompleted ? "LRCLIB started after YTM" : "LRCLIB started alongside YTM");
            lrcTask = fetchLrcLib(lrcCts.Token);
        }

        Exception? ytmError = null;
        var ytm = YtmLyricsResult.Empty;
        try
        {
            ytm = await ytmTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            ytmError = ex;
        }

        if (ytm.HasSynced)
        {
            if (lrcTask is not null)
            {
                lrcCts.Cancel();
                _ = lrcTask.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default); // observed, dropped
            }

            return new LyricsChoice(LyricsSource.YtmSynced, LrcParser.ToLrc(ytm.SyncedLines), ytm.PlainText, ytm.Attribution);
        }

        // YTM finished before the hedge delay without synced lines: LRCLIB starts now.
        lrcTask ??= fetchLrcLib(lrcCts.Token);

        Exception? lrcError = null;
        var lrc = LrcLibOutcome.Empty;
        try
        {
            lrc = await lrcTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            lrcError = ex;
        }

        if (lrc.Instrumental)
        {
            return new LyricsChoice(LyricsSource.Instrumental, null, null, "LRCLIB");
        }

        if (lrc.Synced is { } synced)
        {
            return new LyricsChoice(LyricsSource.LrcLibSynced, synced.SyncedLyrics, synced.PlainLyrics, "LRCLIB");
        }

        if (ytm.HasPlain)
        {
            return new LyricsChoice(LyricsSource.YtmPlain, null, ytm.PlainText, ytm.Attribution);
        }

        if (lrc.Plain is { Instrumental: true })
        {
            return new LyricsChoice(LyricsSource.Instrumental, null, null, "LRCLIB");
        }

        if (lrc.Plain is { } plain)
        {
            return new LyricsChoice(LyricsSource.LrcLibPlain, null, plain.PlainLyrics, "LRCLIB");
        }

        if ((lrcError ?? ytmError) is { } error)
        {
            // Don't cache "no lyrics" because of a network problem; let the caller show an error and retry.
            throw new LyricsLookupException("Lyrics providers could not be reached.", error);
        }

        return new LyricsChoice(LyricsSource.None, null, null, null);
    }
}
