using Boombox.Core.Models;
using Boombox.Playback;
using Xunit;

namespace Boombox.Tests;

public sealed class QueueSnapshotTests
{
    private static Track MakeTrack(string id) => new(id, $"Song {id}", [new ArtistRef("Artist")]);

    [Fact]
    public void RemoveAt_DuplicateTrack_KeepsOtherCopyAfterUnshuffle()
    {
        var state = new QueueOrderState();
        state.SetQueue([MakeTrack("a"), MakeTrack("b"), MakeTrack("c")]);
        state.SetShuffle(true, new Random(3));
        state.EnqueueLast(MakeTrack("b"));

        var firstB = state.Items.ToList().FindIndex(static t => t.VideoId == "b");
        Assert.True(state.RemoveAt(firstB, out _));
        state.SetShuffle(false);

        Assert.Equal(3, state.Items.Count);
        Assert.Single(state.Items, static t => t.VideoId == "b");
    }

    [Fact]
    public void RemoveAt_LastItemWhileShuffled_DoesNotLoseTracksEnqueuedLater()
    {
        var state = new QueueOrderState();
        state.SetQueue([MakeTrack("a"), MakeTrack("b")]);
        state.SetShuffle(true, new Random(5));

        Assert.True(state.RemoveAt(0, out _));
        Assert.True(state.RemoveAt(0, out _));
        Assert.Empty(state.Items);

        state.EnqueueNext(MakeTrack("x"));
        state.EnqueueLast(MakeTrack("y"));
        state.SetShuffle(false);

        Assert.Equal(["x", "y"], state.Items.Select(static t => t.VideoId));
        Assert.Equal("x", state.CurrentTrack?.VideoId);
    }
}
