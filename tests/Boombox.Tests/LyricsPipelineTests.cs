using System.Diagnostics;
using Boombox.Core.Models;
using Boombox.InnerTube.Lyrics;
using Xunit;

namespace Boombox.Tests;

public sealed class LyricsPipelineTests
{
    private static readonly TimeSpan Hedge = TimeSpan.FromMilliseconds(100);

    private static readonly YtmLyricsResult YtmSynced = new([new SyncedLyricLine(TimeSpan.FromSeconds(1), "ytm line")], "ytm plain", "YTM");
    private static readonly YtmLyricsResult YtmPlain = new([], "ytm plain", "YTM");
    private static readonly LrcLibRecord LrcSynced = new(1, "t", "a", null, 200, false, "lrc plain", "[00:01.00]lrc line");
    private static readonly LrcLibRecord LrcPlain = new(2, "t", "a", null, 200, false, "lrc plain", null);

    private sealed class FakeLrcLib(LrcLibOutcome outcome, int delayMs = 0, Exception? error = null)
    {
        public int Calls;
        public bool Cancelled;

        public async Task<LrcLibOutcome> FetchAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            try
            {
                await Task.Delay(delayMs, ct);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }

            return error is null ? outcome : throw error;
        }
    }

    private static Func<CancellationToken, Task<YtmLyricsResult>> Ytm(YtmLyricsResult result, int delayMs = 0, Exception? error = null)
        => async ct =>
        {
            await Task.Delay(delayMs, ct);
            return error is null ? result : throw error;
        };

    [Fact]
    public async Task FastYtmSyncedNeverAsksLrcLib()
    {
        var lrc = new FakeLrcLib(new LrcLibOutcome(LrcSynced, null, false));

        var choice = await LyricsPipeline.RunAsync(Ytm(YtmSynced), lrc.FetchAsync, Hedge);

        Assert.Equal(LyricsSource.YtmSynced, choice.Source);
        Assert.Equal(0, lrc.Calls);
    }

    [Fact]
    public async Task SlowYtmSyncedStillWinsAndCancelsLrcLib()
    {
        var lrc = new FakeLrcLib(new LrcLibOutcome(LrcSynced, null, false), delayMs: 2_000);

        var choice = await LyricsPipeline.RunAsync(Ytm(YtmSynced, delayMs: 400), lrc.FetchAsync, Hedge);

        Assert.Equal(LyricsSource.YtmSynced, choice.Source);
        Assert.Equal(1, lrc.Calls);
        await Task.Delay(50);
        Assert.True(lrc.Cancelled);
    }

    [Fact]
    public async Task SlowYtmWithoutLyricsOverlapsWithLrcLib()
    {
        var lrc = new FakeLrcLib(new LrcLibOutcome(LrcSynced, null, false), delayMs: 600);
        var sw = Stopwatch.StartNew();

        var choice = await LyricsPipeline.RunAsync(Ytm(YtmLyricsResult.Empty, delayMs: 600), lrc.FetchAsync, Hedge);

        Assert.Equal(LyricsSource.LrcLibSynced, choice.Source);
        Assert.Equal("[00:01.00]lrc line", choice.SyncedLrc);
        // One after the other would take 1,200 ms; started at 100 ms, LRCLIB ends near 700 ms.
        Assert.InRange(sw.ElapsedMilliseconds, 600, 1_100);
    }

    [Fact]
    public async Task FastYtmPlainAsksLrcLibRightAway()
    {
        var lrc = new FakeLrcLib(LrcLibOutcome.Empty);

        var choice = await LyricsPipeline.RunAsync(Ytm(YtmPlain), lrc.FetchAsync, TimeSpan.FromSeconds(10));

        Assert.Equal(LyricsSource.YtmPlain, choice.Source);
        Assert.Equal(1, lrc.Calls);
    }

    [Fact]
    public async Task LrcLibSyncedBeatsYtmPlain()
    {
        var choice = await LyricsPipeline.RunAsync(Ytm(YtmPlain), new FakeLrcLib(new LrcLibOutcome(LrcSynced, null, false)).FetchAsync, Hedge);

        Assert.Equal(LyricsSource.LrcLibSynced, choice.Source);
    }

    [Fact]
    public async Task LrcLibInstrumentalBeatsYtmPlain()
    {
        var choice = await LyricsPipeline.RunAsync(Ytm(YtmPlain), new FakeLrcLib(new LrcLibOutcome(null, null, true)).FetchAsync, Hedge);

        Assert.Equal(LyricsSource.Instrumental, choice.Source);
    }

    [Fact]
    public async Task YtmPlainBeatsLrcLibPlain()
    {
        var choice = await LyricsPipeline.RunAsync(Ytm(YtmPlain), new FakeLrcLib(new LrcLibOutcome(null, LrcPlain, false)).FetchAsync, Hedge);

        Assert.Equal(LyricsSource.YtmPlain, choice.Source);
    }

    [Fact]
    public async Task YtmFailureFallsBackToLrcLibPlain()
    {
        var choice = await LyricsPipeline.RunAsync(
            Ytm(YtmLyricsResult.Empty, error: new HttpRequestException("down")),
            new FakeLrcLib(new LrcLibOutcome(null, LrcPlain, false)).FetchAsync,
            Hedge);

        Assert.Equal(LyricsSource.LrcLibPlain, choice.Source);
        Assert.Equal("lrc plain", choice.PlainText);
    }

    [Fact]
    public async Task NothingFoundIsNone()
    {
        var choice = await LyricsPipeline.RunAsync(Ytm(YtmLyricsResult.Empty), new FakeLrcLib(LrcLibOutcome.Empty).FetchAsync, Hedge);

        Assert.Equal(LyricsSource.None, choice.Source);
    }

    [Fact]
    public async Task NothingFoundWithAFailureThrows()
    {
        // A timeout from HttpClient is a TaskCanceledException without the caller cancelling.
        await Assert.ThrowsAsync<LyricsLookupException>(() => LyricsPipeline.RunAsync(
            Ytm(YtmLyricsResult.Empty),
            new FakeLrcLib(LrcLibOutcome.Empty, error: new TaskCanceledException("timeout")).FetchAsync,
            Hedge));
    }
}
