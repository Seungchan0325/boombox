using Boombox.Core.Models;
using Boombox.Playback;
using Boombox.Storage;
using Xunit;

namespace Boombox.Tests;

public sealed class QueuePersistenceTests
{
    private static Track T(int i) => new($"v{i}", $"Track {i}", []);

    [Fact]
    public void BoundQueue_KeepsCurrentTrackWhenItIsPastTheLimit()
    {
        var queue = Enumerable.Range(0, 800).Select(T).ToArray();

        var (bounded, index) = PlaybackStateRepository.BoundQueue(queue, currentIndex: 700);

        Assert.Equal(PlaybackStateRepository.MaxPersistedQueueItems, bounded.Length);
        Assert.InRange(index, 0, bounded.Length - 1);
        Assert.Equal("v700", bounded[index].VideoId);
    }

    [Fact]
    public void BoundQueue_LeavesShortQueuesUnchanged()
    {
        var queue = Enumerable.Range(0, 10).Select(T).ToArray();

        var (bounded, index) = PlaybackStateRepository.BoundQueue(queue, currentIndex: 3);

        Assert.Equal(10, bounded.Length);
        Assert.Equal(3, index);
    }

    [Fact]
    public void AppendUnique_WithShuffleOnSingleTrack_RestoresOrderWhenShuffleTurnsOff()
    {
        var state = new QueueOrderState();
        state.SetQueue([T(0)], 0);
        state.SetShuffle(true);

        var appended = Enumerable.Range(1, 30).Select(T).ToArray();
        state.AppendUnique(appended, new Random(1234));

        // Appended radio tracks are shuffled while shuffle is on...
        Assert.NotEqual(appended.Select(t => t.VideoId), state.Items.Skip(1).Select(t => t.VideoId));

        // ...and come back in their original order when it is turned off.
        state.SetShuffle(false);
        Assert.Equal(Enumerable.Range(0, 31).Select(i => $"v{i}"), state.Items.Select(t => t.VideoId));
        Assert.Equal("v0", state.CurrentTrack?.VideoId);
    }
}
