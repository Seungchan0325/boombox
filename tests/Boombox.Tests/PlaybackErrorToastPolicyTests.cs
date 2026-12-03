using Boombox.Core.Models;
using Boombox.Integration;
using Xunit;

namespace Boombox.Tests;

public sealed class PlaybackErrorToastPolicyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static Track TrackNo(int n) => new($"v{n}", $"Song {n}", [new ArtistRef("Artist")]);

    private static PlaybackSnapshot Snapshot(Track? track, PlaybackStatus status, string? error = null)
        => PlaybackSnapshot.Empty with { CurrentTrack = track, Status = status, ErrorMessage = error };

    private static PlaybackSnapshot Failed(int n, string reason = "Sign in to confirm your age")
        => Snapshot(TrackNo(n), PlaybackStatus.Error, reason);

    [Fact]
    public void FailureInTray_ShowsToastWithTheReason()
    {
        var policy = new PlaybackErrorToastPolicy();

        var toast = policy.OnSnapshot(Failed(1, "This video is unavailable"), isHiddenInTray: true, T0);

        Assert.NotNull(toast);
        Assert.Equal("v1", toast.Track.VideoId);
        Assert.Equal("This video is unavailable", toast.Reason);
        Assert.Equal(1, toast.FailureCount);
        Assert.False(toast.Silent);
    }

    [Fact]
    public void FailureWithWindowOpen_NoToast_AndNotLaterWhenHidden()
    {
        var policy = new PlaybackErrorToastPolicy();

        Assert.Null(policy.OnSnapshot(Failed(1), isHiddenInTray: false, T0));

        // The banner already showed it; the engine keeps republishing the error after the window hides.
        Assert.Null(policy.OnSnapshot(Failed(1), isHiddenInTray: true, T0.AddSeconds(30)));
    }

    [Fact]
    public void RepublishedErrorSnapshot_OneToastPerFailure()
    {
        var policy = new PlaybackErrorToastPolicy();

        Assert.NotNull(policy.OnSnapshot(Failed(1), true, T0));
        Assert.Null(policy.OnSnapshot(Failed(1), true, T0.AddSeconds(1)));
        Assert.Null(policy.OnSnapshot(Failed(1), true, T0.AddMinutes(2)));
    }

    [Fact]
    public void SameTrackFailsAgainAfterPlaying_ShowsAgain()
    {
        var policy = new PlaybackErrorToastPolicy();

        Assert.NotNull(policy.OnSnapshot(Failed(1), true, T0));
        Assert.Null(policy.OnSnapshot(Snapshot(TrackNo(1), PlaybackStatus.Playing), true, T0.AddSeconds(10)));

        Assert.NotNull(policy.OnSnapshot(Failed(1), true, T0.AddSeconds(20)));
    }

    [Fact]
    public void BurstOfFailures_FoldsIntoOneSilentlyUpdatedToast()
    {
        var policy = new PlaybackErrorToastPolicy();

        var first = policy.OnSnapshot(Failed(1), true, T0);
        policy.OnSnapshot(Snapshot(TrackNo(2), PlaybackStatus.Opening), true, T0.AddSeconds(1));
        var second = policy.OnSnapshot(Failed(2, "Video unavailable"), true, T0.AddSeconds(2));
        var third = policy.OnSnapshot(Failed(3), true, T0.AddSeconds(6));

        Assert.False(first!.Silent);
        Assert.True(second!.Silent);
        Assert.Equal(2, second.FailureCount);
        Assert.Equal("Video unavailable", second.Reason);

        // Each failure extends the burst: 4 s after the previous one is still the same toast.
        Assert.True(third!.Silent);
        Assert.Equal(3, third.FailureCount);
    }

    [Fact]
    public void FailureAfterQuietPeriod_PopsUpAgain()
    {
        var policy = new PlaybackErrorToastPolicy();

        policy.OnSnapshot(Failed(1), true, T0);
        var later = policy.OnSnapshot(Failed(2), true, T0 + PlaybackErrorToastPolicy.BurstWindow);

        Assert.False(later!.Silent);
        Assert.Equal(1, later.FailureCount);
    }

    [Fact]
    public void WindowShown_EndsTheBurst()
    {
        var policy = new PlaybackErrorToastPolicy();

        policy.OnSnapshot(Failed(1), true, T0);
        policy.OnWindowShown();
        var next = policy.OnSnapshot(Failed(2), true, T0.AddSeconds(1));

        Assert.False(next!.Silent);
        Assert.Equal(1, next.FailureCount);
    }

    [Theory]
    [InlineData(PlaybackStatus.Error, null)]
    [InlineData(PlaybackStatus.Error, " ")]
    [InlineData(PlaybackStatus.Paused, "stale")]
    [InlineData(PlaybackStatus.Stopped, "stale")]
    public void NoErrorText_OrNotAnError_NoToast(PlaybackStatus status, string? error)
    {
        var policy = new PlaybackErrorToastPolicy();

        Assert.Null(policy.OnSnapshot(Snapshot(TrackNo(1), status, error), true, T0));
    }

    [Fact]
    public void ErrorWithoutTrack_NoToast()
    {
        var policy = new PlaybackErrorToastPolicy();

        Assert.Null(policy.OnSnapshot(Snapshot(null, PlaybackStatus.Error, "boom"), true, T0));
    }
}
