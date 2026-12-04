using System.Net;
using Boombox.Core;
using Boombox.Core.Models;
using Boombox.InnerTube.Streaming;
using Boombox.Integration;
using Boombox.Playback;
using Xunit;

namespace Boombox.Tests;

/// <summary>Regression tests for the playback / queue / streaming fixes from the 2026-12-04 QA and review.</summary>
public sealed class PlaybackQueueFixTests
{
    private static Track T(string id) => new(id, id, []);

    private static List<Track> Tracks(string prefix, int count)
        => Enumerable.Range(0, count).Select(i => T($"{prefix}{i}")).ToList();

    // --- Long playlist: the rest after the first page --------------------------------------------

    [Fact]
    public async Task CollectionPaging_LoadsEveryPageAfterTheFirst()
    {
        // A 250-track playlist: the page shows 100, two more continuation pages hold the rest.
        var pages = new Dictionary<string, CollectionDetail>
        {
            ["c1"] = Page(Tracks("b", 100), "c2"),
            ["c2"] = Page(Tracks("c", 50), null),
        };

        var rest = await CollectionPaging.LoadAllAsync("c1", (token, _) => Task.FromResult(pages[token]));

        Assert.Equal(150, rest.Count);
        Assert.Equal("b0", rest[0].VideoId);
        Assert.Equal("c49", rest[^1].VideoId);
    }

    [Fact]
    public async Task CollectionPaging_StopsOnRepeatedTokenEmptyPageOrLaterFailure()
    {
        var calls = 0;
        var looping = await CollectionPaging.LoadAllAsync("same", (_, _) => { calls++; return Task.FromResult(Page(Tracks("x", 2), "same")); });
        Assert.Equal(2, looping.Count);
        Assert.Equal(1, calls);

        var empty = await CollectionPaging.LoadAllAsync("c1", (_, _) => Task.FromResult(Page([], "c2")));
        Assert.Empty(empty);

        var failingLater = await CollectionPaging.LoadAllAsync("c1", (token, _) => token == "c1"
            ? Task.FromResult(Page(Tracks("a", 3), "c2"))
            : throw new HttpRequestException("offline"));
        Assert.Equal(3, failingLater.Count);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            CollectionPaging.LoadAllAsync("c1", (_, _) => throw new HttpRequestException("offline")));
    }

    [Fact]
    public void AppendCollectionRest_PlayAllKeepsPlaylistOrder()
    {
        var state = new QueueOrderState();
        state.SetQueue(Tracks("a", 100), 0);

        var added = state.AppendCollectionRest(Tracks("b", 100), scatter: false);

        Assert.Equal(100, added);
        Assert.Equal(200, state.Items.Count);
        Assert.Equal(Tracks("a", 100).Concat(Tracks("b", 100)).Select(t => t.VideoId), state.Items.Select(t => t.VideoId));
    }

    [Fact]
    public void AppendCollectionRest_ShuffleScattersOnlyAmongUpcomingTracks()
    {
        var state = new QueueOrderState();
        state.SetQueue(Tracks("a", 10), 0);
        state.TrySelectIndex(3); // three already played
        var playedAndCurrent = state.Items.Take(4).ToList();

        state.AppendCollectionRest(Tracks("b", 20), scatter: true, new Random(7));

        Assert.Equal(30, state.Items.Count);
        Assert.Equal(3, state.CurrentIndex);
        Assert.Equal(playedAndCurrent, state.Items.Take(4)); // nothing lands before what's playing
        Assert.Equal(20, state.Items.Count(t => t.VideoId.StartsWith('b')));
        // Scattered, not just appended in a block at the end.
        Assert.Contains(state.Items.Skip(4).Take(16), t => t.VideoId.StartsWith('b'));
    }

    [Fact]
    public void AppendCollectionRest_KeepsDuplicatesAndShuffleSnapshot()
    {
        var state = new QueueOrderState();
        state.SetQueue([T("a"), T("b")], 0);
        state.SetShuffle(true, new Random(1));

        state.AppendCollectionRest([T("a"), T("c")], scatter: false, new Random(1));
        state.SetShuffle(false);

        // Playlists can hold a song twice; turning shuffle off restores the playlist order.
        Assert.Equal(["a", "b", "a", "c"], state.Items.Select(t => t.VideoId));
    }

    // --- Repeat All wrap item -------------------------------------------------------------------

    [Fact]
    public void EnqueueLast_OnLastTrackWithRepeatAll_ChangesTheNextEntry()
    {
        var state = new QueueOrderState();
        state.SetQueue([T("a"), T("b")], 1);
        state.CycleRepeatMode(); // All
        var wrapNext = state.NextTrack; // the pre-warmed wrap-around item: "a"

        state.EnqueueLast(T("c"));

        Assert.Equal("a", wrapNext!.VideoId);
        Assert.Equal("c", state.NextTrack!.VideoId);
        Assert.False(QueueOrderState.IsSameQueueEntry(wrapNext, state.NextTrack)); // → controller drops the prefetch
    }

    [Fact]
    public void IsSameQueueEntry_ComparesEntriesNotEqualRecords()
    {
        var first = T("a");
        var duplicate = T("a");

        Assert.True(QueueOrderState.IsSameQueueEntry(first, first));
        Assert.False(QueueOrderState.IsSameQueueEntry(first, duplicate));
        Assert.True(QueueOrderState.IsSameQueueEntry(null, null));
    }

    // --- RestoreState without a shuffle snapshot (review finding: not confirmed) ---------------

    [Fact]
    public void RestoredShuffledQueue_PlaysEachRemainingTrackOnceInSavedOrder()
    {
        // The saved queue is the order being played (already shuffled) plus the index.
        var saved = new[] { T("d"), T("a"), T("c"), T("e"), T("b") };
        var state = new QueueOrderState();
        state.RestoreState(saved, 1, isShuffleEnabled: true, RepeatMode.Off);

        var played = new List<string> { state.CurrentTrack!.VideoId };
        while (state.TryAdvance(fromTrackEnded: true, out _))
        {
            played.Add(state.CurrentTrack!.VideoId);
        }

        Assert.Equal(["a", "c", "e", "b"], played);
    }

    // --- Range fetch retry ----------------------------------------------------------------------

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public void RangeFetchRetry_StatusCodes(HttpStatusCode status, bool transient)
        => Assert.Equal(transient, RangeFetchRetryPolicy.IsTransient(new HttpRequestException("x", null, status)));

    [Fact]
    public void RangeFetchRetry_NetworkErrorsAreRetriedABoundedNumberOfTimes()
    {
        var dropped = new HttpRequestException("connection reset");
        var timeout = new TaskCanceledException("timeout", new TimeoutException());

        Assert.True(RangeFetchRetryPolicy.ShouldRetry(dropped, 0, CancellationToken.None));
        Assert.True(RangeFetchRetryPolicy.ShouldRetry(timeout, 1, CancellationToken.None));
        Assert.True(RangeFetchRetryPolicy.ShouldRetry(new IOException("broken pipe"), 0, CancellationToken.None));
        Assert.False(RangeFetchRetryPolicy.ShouldRetry(dropped, RangeFetchRetryPolicy.MaxRetries, CancellationToken.None));
        Assert.False(RangeFetchRetryPolicy.ShouldRetry(new OperationCanceledException(), 0, CancellationToken.None));
        Assert.False(RangeFetchRetryPolicy.ShouldRetry(dropped, 0, new CancellationToken(canceled: true)));
        Assert.False(RangeFetchRetryPolicy.ShouldRetry(new InvalidOperationException(), 0, CancellationToken.None));
        Assert.True(RangeFetchRetryPolicy.Delay(1) > RangeFetchRetryPolicy.Delay(0));
    }

    // --- AAC preference -------------------------------------------------------------------------

    [Theory]
    [InlineData(AudioQuality.High, 141)]
    [InlineData(AudioQuality.Normal, 140)]
    [InlineData(AudioQuality.Low, 139)]
    public void AacPreferred_ResolverAsksForAacFirst(AudioQuality quality, int expectedItag)
        => Assert.Equal(expectedItag, AudioFormatPriority.GetItags(new StreamProfile(quality, CodecPreference.AacFirst, IsOpusSupported: true))[0]);

    [Theory]
    [InlineData(CodecPreference.AacFirst, false, true, CodecPreference.AacFirst)]
    [InlineData(CodecPreference.AacFirst, true, true, CodecPreference.OpusFirst)]
    [InlineData(CodecPreference.AacFirst, true, false, CodecPreference.AacFirst)]
    [InlineData(CodecPreference.OpusFirst, true, true, CodecPreference.OpusFirst)]
    public void CodecFallback_OnlyAfterAacFailedThisSession(CodecPreference preferred, bool aacFailed, bool opus, CodecPreference expected)
        => Assert.Equal(expected, CodecFallbackPolicy.Effective(preferred, aacFailed, opus));

    // --- Toast / media key commands -------------------------------------------------------------

    [Fact]
    public async Task QueueCommand_WaitsForTheSavedQueueBeforeRunning()
    {
        var restored = new TaskCompletionSource();
        var order = new List<string>();

        var run = QueueCommandRunner.RunAsync(
            "Toast Next",
            () => { order.Add("next"); return Task.CompletedTask; },
            restored.Task,
            TimeSpan.FromSeconds(10),
            _ => { });

        await Task.Delay(50);
        order.Add("restored");
        restored.SetResult();

        Assert.True(await run);
        Assert.Equal(["restored", "next"], order);
    }

    [Fact]
    public async Task QueueCommand_FailureIsLoggedAndObserved_AndRestoreWaitIsBounded()
    {
        var log = new List<string>();

        var ok = await QueueCommandRunner.RunAsync(
            "Media key Next",
            () => Task.FromException(new HttpRequestException("stream resolution failed")),
            new TaskCompletionSource().Task, // never restored (sign-in screen)
            TimeSpan.FromMilliseconds(50),
            log.Add);

        Assert.False(ok);
        Assert.Contains(log, l => l.Contains("not loaded after", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("Media key Next failed: HttpRequestException: stream resolution failed", StringComparison.Ordinal));
    }

    private static CollectionDetail Page(IReadOnlyList<Track> tracks, string? continuation)
        => new("VLPL", "PL", "p", null, null, null, null, null, null, IsAlbum: false, IsOwned: false, IsLikedSongs: false, tracks, continuation);
}
