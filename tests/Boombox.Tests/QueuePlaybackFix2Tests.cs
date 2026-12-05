using Boombox.Core.Models;
using Boombox.InnerTube.Lyrics;
using Boombox.InnerTube.Streaming;
using Boombox.Playback;
using Xunit;

namespace Boombox.Tests;

/// <summary>Regression tests for the queue / playback / lyrics-timing fixes from laptop QA round 2.</summary>
public sealed class QueuePlaybackFix2Tests
{
    private static Track T(string id, bool available = true, TimeSpan duration = default)
        => new(id, id, [], Duration: duration) { IsAvailable = available };

    private static List<Track> Tracks(string prefix, int count)
        => Enumerable.Range(1, count).Select(i => T($"{prefix}{i}")).ToList();

    private static string[] Ids(QueueOrderState state) => state.Items.Select(static t => t.VideoId).ToArray();

    // --- UI-5 / CR-5: "Play next" on a collection card ------------------------------------------

    [Fact]
    public void EnqueueNextRange_IntoEmptyQueue_StartsWithTheFirstTrack()
    {
        var state = new QueueOrderState();

        var mustStart = state.EnqueueNextRange(Tracks("t", 4));

        Assert.True(mustStart);
        Assert.Equal(0, state.CurrentIndex);
        Assert.Equal("t1", state.CurrentTrack!.VideoId);
        Assert.Equal(["t1", "t2", "t3", "t4"], Ids(state));
    }

    [Fact]
    public void EnqueueNextRange_WhilePlaying_KeepsCollectionOrderRightAfterTheCurrentTrack()
    {
        var state = new QueueOrderState();
        state.SetQueue([T("a"), T("b"), T("c")], 1);

        var mustStart = state.EnqueueNextRange(Tracks("t", 3));

        Assert.False(mustStart);
        Assert.Equal("b", state.CurrentTrack!.VideoId);
        Assert.Equal(["a", "b", "t1", "t2", "t3", "c"], Ids(state));
    }

    [Fact]
    public void EnqueueLastRange_IntoEmptyQueue_StartsWithTheFirstTrack()
    {
        var state = new QueueOrderState();

        Assert.True(state.EnqueueLastRange(Tracks("t", 3)));
        Assert.Equal("t1", state.CurrentTrack!.VideoId);

        Assert.False(state.EnqueueLastRange(Tracks("u", 2)));
        Assert.Equal(["t1", "t2", "t3", "u1", "u2"], Ids(state));
    }

    [Fact]
    public void EnqueueNextRange_WithShuffleOn_SurvivesTurningShuffleOff()
    {
        var state = new QueueOrderState();
        state.SetQueue([T("a"), T("b"), T("c")], 0);
        state.SetShuffle(true, new Random(1));

        state.EnqueueNextRange([T("x"), T("y")]);
        state.SetShuffle(false);

        Assert.Equal(5, state.Items.Count);
        Assert.Contains(state.Items, t => t.VideoId == "x");
        Assert.Contains(state.Items, t => t.VideoId == "y");
    }

    // --- CR-3: Play all / Shuffle with a greyed-out first row ------------------------------------

    [Fact]
    public void PlayAll_WithUnavailableFirstRow_StartsWithTheFirstPlayableRow()
    {
        var tracks = new[] { T("gone", available: false), T("a"), T("gone2", available: false), T("b") };

        Assert.True(QueueOrderState.TrySelectPlayable(tracks, pickedIndex: null, out var playable, out var start));

        Assert.Equal(["a", "b"], playable.Select(static t => t.VideoId));
        Assert.Equal(0, start);
    }

    [Fact]
    public void PickedRow_Unavailable_IsRefused_ButAPlayableRowKeepsItsPlace()
    {
        var tracks = new[] { T("a"), T("gone", available: false), T("b"), T("c") };

        Assert.False(QueueOrderState.TrySelectPlayable(tracks, pickedIndex: 1, out _, out _));

        Assert.True(QueueOrderState.TrySelectPlayable(tracks, pickedIndex: 3, out var playable, out var start));
        Assert.Equal(["a", "b", "c"], playable.Select(static t => t.VideoId));
        Assert.Equal("c", playable[start].VideoId);
    }

    [Fact]
    public void PlayAll_NothingPlayable_IsRefused()
    {
        Assert.False(QueueOrderState.TrySelectPlayable([T("x", available: false)], null, out _, out _));
        Assert.False(QueueOrderState.TrySelectPlayable([], null, out _, out _));
    }

    [Fact]
    public void PlayAll_AllPlayable_KeepsTheListAndPickedIndex()
    {
        var tracks = Tracks("t", 3);
        Assert.True(QueueOrderState.TrySelectPlayable(tracks, 2, out var playable, out var start));
        Assert.Same(tracks, playable);
        Assert.Equal(2, start);
    }

    // --- CR-9: Repeat All + appended radio tracks ------------------------------------------------

    [Fact]
    public void RepeatAll_OnLastTrack_AppendingRadioTracksChangesTheNextEntry()
    {
        // The controller only drops the pre-warmed (gapless) next item when the next queue entry
        // changed; on the last track with Repeat All that entry is the wrap-around to track 1.
        var state = new QueueOrderState();
        state.SetQueue([T("a"), T("b")], 1);
        state.CycleRepeatMode(); // All
        var nextBefore = state.NextTrack;
        Assert.Equal("a", nextBefore!.VideoId);

        state.AppendUnique([T("radio1"), T("radio2")]);

        Assert.False(QueueOrderState.IsSameQueueEntry(nextBefore, state.NextTrack));
        Assert.Equal("radio1", state.NextTrack!.VideoId);
    }

    [Fact]
    public void RepeatOne_AndBack_ChangesTheNextEntryBothWays()
    {
        var state = new QueueOrderState();
        state.SetQueue([T("a"), T("b"), T("c")], 0);
        var next = state.NextTrack;

        state.CycleRepeatMode(); // All: same next entry
        Assert.True(QueueOrderState.IsSameQueueEntry(next, state.NextTrack));

        state.CycleRepeatMode(); // One: the current track repeats
        Assert.False(QueueOrderState.IsSameQueueEntry(next, state.NextTrack));
        var repeatOneNext = state.NextTrack;

        state.CycleRepeatMode(); // Off: the real next track is back
        Assert.False(QueueOrderState.IsSameQueueEntry(repeatOneNext, state.NextTrack));
        Assert.True(QueueOrderState.IsSameQueueEntry(next, state.NextTrack));
    }

    // --- CR-2: Opus before AAC on a PC that plays Opus -------------------------------------------

    [Theory]
    [InlineData(AudioQuality.High)]
    [InlineData(AudioQuality.Normal)]
    [InlineData(AudioQuality.Low)]
    public void OpusFirst_RanksEveryOpusItagAboveEveryAacItag(AudioQuality quality)
    {
        int[] opus = [774, 251, 250, 249];
        int[] aac = [141, 140, 139];
        var itags = AudioFormatPriority.GetItags(new StreamProfile(quality, CodecPreference.OpusFirst, IsOpusSupported: true));

        var lastOpus = itags.Select((itag, i) => (itag, i)).Where(x => opus.Contains(x.itag)).Max(x => x.i);
        var firstAac = itags.Select((itag, i) => (itag, i)).Where(x => aac.Contains(x.itag)).Min(x => x.i);
        Assert.True(lastOpus < firstAac, string.Join(",", itags));
    }

    [Fact]
    public void OpusFirst_High_TrackWithout774_Picks251Not141()
    {
        var high = new StreamProfile(AudioQuality.High, CodecPreference.OpusFirst, IsOpusSupported: true);
        int[] offered = [140, 141, 251, 250];

        var picked = AudioFormatPriority.GetItags(high).First(offered.Contains);

        Assert.Equal(251, picked);
        Assert.True(AudioFormatPriority.IsBetter(high, 251, 141));
    }

    [Fact]
    public void NoOpus_StillUsesAac()
        => Assert.Equal(141, AudioFormatPriority.GetItags(new StreamProfile(AudioQuality.High, CodecPreference.OpusFirst, IsOpusSupported: false))[0]);

    // --- CR-11: pinned device lost while playing --------------------------------------------------

    [Theory]
    [InlineData(true, false, true, false)]   // keep playing on the default device
    [InlineData(true, true, false, true)]    // paused, and the notice says so
    [InlineData(false, false, false, false)] // was paused: stays paused, plain notice
    [InlineData(false, true, false, false)]
    public void PinnedDeviceLoss_UsesThePlayStateFromBeforeTheLoss(bool wasPlaying, bool pauseOnRemoval, bool resume, bool reportPaused)
        => Assert.Equal((resume, reportPaused), AudioDeviceRecoveryPolicy.AfterPinnedDeviceLoss(wasPlaying, pauseOnRemoval));

    // --- UI-8 / CR-1: lyrics lookup while a track opens ------------------------------------------

    private static PlaybackSnapshot Snap(Track? track, PlaybackStatus status, TimeSpan duration)
        => PlaybackSnapshot.Empty with { CurrentTrack = track, Status = status, Duration = duration };

    [Fact]
    public void Lyrics_DurationlessTrack_WaitsWhileOpening()
        => Assert.False(LyricsLookupTiming.CanLookUp(Snap(T("card"), PlaybackStatus.Opening, TimeSpan.Zero)));

    [Fact]
    public void Lyrics_DurationlessTrack_LooksUpOnceOpenedWithTheReportedLength()
        => Assert.True(LyricsLookupTiming.CanLookUp(Snap(T("card"), PlaybackStatus.Playing, TimeSpan.FromSeconds(178))));

    [Fact]
    public void Lyrics_TrackWithKnownLength_LooksUpRightAway()
        => Assert.True(LyricsLookupTiming.CanLookUp(Snap(T("row", duration: TimeSpan.FromSeconds(178)), PlaybackStatus.Opening, TimeSpan.FromSeconds(178))));

    [Theory]
    [InlineData(PlaybackStatus.Paused)]
    [InlineData(PlaybackStatus.Error)]
    [InlineData(PlaybackStatus.Stopped)]
    public void Lyrics_DurationlessTrack_NotOpening_DoesNotWaitForever(PlaybackStatus status)
        => Assert.True(LyricsLookupTiming.CanLookUp(Snap(T("card"), status, TimeSpan.Zero)));
}
