using Boombox.Core.Models;
using Boombox.Playback;
using Xunit;

namespace Boombox.Tests;

public sealed class QueueDurationTests
{
    private static Track MakeTrack(string id, TimeSpan duration = default) =>
        new(id, $"Song {id}", [new ArtistRef("Artist")], Duration: duration);

    [Fact]
    public void UpdateMissingTrackDuration_FillsZeroDuration()
    {
        var state = new QueueOrderState();
        state.SetQueue([MakeTrack("card"), MakeTrack("known", TimeSpan.FromSeconds(200))]);

        Assert.True(state.UpdateMissingTrackDuration("card", TimeSpan.FromSeconds(179)));

        Assert.Equal(TimeSpan.FromSeconds(179), state.Items[0].Duration);
        Assert.Equal(TimeSpan.FromSeconds(200), state.Items[1].Duration);
    }

    [Fact]
    public void UpdateMissingTrackDuration_KeepsKnownDurationAndReportsNoChange()
    {
        var state = new QueueOrderState();
        state.SetQueue([MakeTrack("known", TimeSpan.FromSeconds(200))]);

        Assert.False(state.UpdateMissingTrackDuration("known", TimeSpan.FromSeconds(199)));
        Assert.False(state.UpdateMissingTrackDuration("missing", TimeSpan.FromSeconds(10)));
        Assert.False(state.UpdateMissingTrackDuration("known", TimeSpan.Zero));

        Assert.Equal(TimeSpan.FromSeconds(200), state.Items[0].Duration);
    }

    [Fact]
    public void UpdateMissingTrackDuration_SurvivesUnshuffle()
    {
        var state = new QueueOrderState();
        state.SetQueue([MakeTrack("a"), MakeTrack("b"), MakeTrack("c")]);
        state.SetShuffle(true, new Random(7));

        Assert.True(state.UpdateMissingTrackDuration("b", TimeSpan.FromSeconds(90)));
        state.SetShuffle(false);

        Assert.Equal(TimeSpan.FromSeconds(90), state.Items.Single(static t => t.VideoId == "b").Duration);
    }
}
