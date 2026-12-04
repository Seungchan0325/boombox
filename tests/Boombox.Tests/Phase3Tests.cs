using Boombox.Core.Models;
using Boombox.Integration;
using Boombox.Playback;
using Boombox.ViewModels;
using Xunit;

namespace Boombox.Tests;

public sealed class Phase3Tests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TrayLifecycle_HidesThenUnloadsAfterIdleWindow_AndReportsPreviousStateOnRestore()
    {
        var lifecycle = new TrayLifecycle();

        Assert.True(lifecycle.Hide(T0));
        Assert.False(lifecycle.Hide(T0.AddSeconds(5))); // already hidden: the idle clock is not reset
        Assert.Equal(WindowLifecycleState.TrayStage1Hidden, lifecycle.State);

        Assert.False(lifecycle.ShouldEnterStage2(T0.AddSeconds(59)));
        Assert.Equal(TimeSpan.FromSeconds(1), lifecycle.RemainingUntilStage2(T0.AddSeconds(59)));
        Assert.True(lifecycle.ShouldEnterStage2(T0.AddSeconds(60)));
        Assert.True(lifecycle.MarkStage2Unloaded());
        Assert.False(lifecycle.MarkStage2Unloaded());

        Assert.Equal(WindowLifecycleState.TrayStage2Unloaded, lifecycle.Restore());
        Assert.Equal(WindowLifecycleState.Active, lifecycle.State);
        Assert.False(lifecycle.ShouldEnterStage2(T0.AddHours(1)));
    }

    [Fact]
    public void TrayLifecycle_RestoreDuringStage1_SkipsUnload()
    {
        var lifecycle = new TrayLifecycle(TimeSpan.FromSeconds(10));
        lifecycle.Hide(T0);

        Assert.Equal(WindowLifecycleState.TrayStage1Hidden, lifecycle.Restore());
        Assert.False(lifecycle.MarkStage2Unloaded());
        Assert.Equal(Timeout.InfiniteTimeSpan, lifecycle.RemainingUntilStage2(T0.AddSeconds(30)));
    }

    [Theory]
    [InlineData("--jump playlist:VLLM", "VLLM")]
    [InlineData("--JUMP playlist:VLPLabc_123-x", "VLPLabc_123-x")]
    [InlineData("--other 1 --jump \"playlist:MPREb_q1w2\"", "MPREb_q1w2")]
    public void JumpListArguments_ParsesPlaylistTargets(string arguments, string expectedId)
    {
        Assert.True(JumpListArguments.TryParse(arguments, out var target));
        Assert.Equal(new JumpTarget(JumpTargetKind.Playlist, expectedId), target);
        Assert.Equal($"--jump playlist:{expectedId}", JumpListArguments.ForPlaylist(expectedId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("--jump")]
    [InlineData("--jump artist:UC123")]
    [InlineData("--jump playlist:")]
    [InlineData("--jump playlist:../../etc")]
    [InlineData("--jump playlist:VL%20x")]
    public void JumpListArguments_RejectsUnknownOrUnsafeTargets(string? arguments)
    {
        Assert.False(JumpListArguments.TryParse(arguments, out var target));
        Assert.Null(target);
    }

    [Fact]
    public void RecentCollectionList_MovesRevisitsToFront_DedupesCapsAndSkipsLikedMusic()
    {
        var list = new List<RecentCollectionEntry>();
        for (var i = 1; i <= 6; i++)
        {
            list = RecentCollectionList.Push(list, $"VLPL{i}", $"List {i}");
        }

        Assert.Equal(RecentCollectionList.MaxEntries, list.Count);
        Assert.Equal(["VLPL6", "VLPL5", "VLPL4", "VLPL3", "VLPL2"], list.Select(e => e.BrowseId));

        // Revisit without a title keeps the known title and moves it to the front.
        list = RecentCollectionList.Push(list, "VLPL3", null);
        Assert.Equal("VLPL3", list[0].BrowseId);
        Assert.Equal("List 3", list[0].Title);
        Assert.Equal(5, list.Count);

        var unchanged = RecentCollectionList.Push(list, "VLLM", "좋아요 표시한 음악");
        Assert.Equal(list, unchanged);

        var untitled = RecentCollectionList.Push(list, "VLPLnew", "  ");
        Assert.DoesNotContain(untitled, e => e.BrowseId == "VLPLnew");
    }

    [Fact]
    public void ShellTextFormat_BuildsTooltipWithinShellLimits()
    {
        var track = new Track("v1", new string('가', 200), [new ArtistRef("A&B")]);
        var tooltip = ShellTextFormat.BuildTrayTooltip(track, isPlaying: true);

        Assert.True(tooltip.Length <= ShellTextFormat.TrayTooltipMaxChars);
        Assert.StartsWith("Boombox Deck\n▶ ", tooltip);
        Assert.EndsWith("…", tooltip);
        Assert.Equal("Boombox Deck", ShellTextFormat.BuildTrayTooltip(null, isPlaying: false));

        var header = ShellTextFormat.BuildMenuHeader(new Track("v2", "Song", [new ArtistRef("A&B")]), "Nothing & playing");
        Assert.Equal("Song — A&&B", header);
        Assert.Equal("Nothing && playing", ShellTextFormat.BuildMenuHeader(null, "Nothing & playing"));
    }

    [Fact]
    public void ShellTextFormat_TruncateNeverSplitsSurrogatePairs()
    {
        var text = "ab\U0001F3B5cd"; // 'a','b',high,low,'c','d'
        var truncated = ShellTextFormat.Truncate(text, 4);
        Assert.Equal("ab…", truncated);
    }

    [Fact]
    public void AudioDeviceRecoveryPolicy_RecognizesDeviceInvalidatedHResults()
    {
        Assert.True(AudioDeviceRecoveryPolicy.IsDeviceInvalidatedHResult(unchecked((int)0x88890004)));
        Assert.True(AudioDeviceRecoveryPolicy.IsDeviceInvalidatedHResult(unchecked((int)0xC00D4E86)));
        Assert.False(AudioDeviceRecoveryPolicy.IsDeviceInvalidatedHResult(unchecked((int)0x80004005)));
    }

    [Fact]
    public void AudioDeviceRecoveryPolicy_AutoReturnsOnlyTheLostDeviceWithinWindow()
    {
        const string dac = @"\\?\SWD#MMDEVAPI#{0.0.0.00000000}.{dac}";
        Assert.True(AudioDeviceRecoveryPolicy.ShouldAutoReturn(dac, T0, dac.ToUpperInvariant(), T0.AddSeconds(29), userChangedDeviceSinceLoss: false));
        Assert.False(AudioDeviceRecoveryPolicy.ShouldAutoReturn(dac, T0, dac, T0.AddSeconds(31), userChangedDeviceSinceLoss: false));
        Assert.False(AudioDeviceRecoveryPolicy.ShouldAutoReturn(dac, T0, dac, T0.AddSeconds(5), userChangedDeviceSinceLoss: true));
        Assert.False(AudioDeviceRecoveryPolicy.ShouldAutoReturn(dac, T0, "other", T0.AddSeconds(5), userChangedDeviceSinceLoss: false));
        Assert.False(AudioDeviceRecoveryPolicy.ShouldAutoReturn(null, null, dac, T0, userChangedDeviceSinceLoss: false));

        Assert.True(AudioDeviceRecoveryPolicy.IsPinnedDeviceRemoval(dac, dac));
        Assert.False(AudioDeviceRecoveryPolicy.IsPinnedDeviceRemoval(null, dac));
    }

    [Fact]
    public void NavigationStateStore_KeepsMostRecentBackStackAndTakesOnce()
    {
        var store = new NavigationStateStore();
        var back = Enumerable.Range(0, 30).Select(i => new NavigationEntrySnapshot(typeof(string), i)).ToList();
        var current = new NavigationEntrySnapshot(typeof(int), "detail");

        store.Save(current, back, verticalOffset: 812.5);

        var snapshot = store.Take();
        Assert.NotNull(snapshot);
        Assert.Equal(current, snapshot.Current);
        Assert.Equal(NavigationStateStore.MaxBackStackEntries, snapshot.BackStack.Count);
        Assert.Equal(6, snapshot.BackStack[0].Parameter); // oldest entries dropped
        Assert.Equal(29, snapshot.BackStack[^1].Parameter); // previous page kept
        Assert.Equal(812.5, snapshot.VerticalOffset);
        Assert.Null(store.Take());

        store.Save(current, [], double.NaN);
        Assert.Equal(0, store.Take()!.VerticalOffset);
    }

    [Fact]
    public void NavigationStateStore_DropsOneShotActionsFromSavedParameters()
    {
        var store = new NavigationStateStore();
        var current = new NavigationEntrySnapshot(typeof(int), new SearchNavigationRequest("coldplay Yellow", AutoPlayFirst: true));
        var back = new[]
        {
            new NavigationEntrySnapshot(typeof(int), new SearchNavigationRequest("older", AutoPlayFirst: true)),
            new NavigationEntrySnapshot(typeof(string), "detail"),
        };

        store.Save(current, back, verticalOffset: 0);

        var snapshot = store.Take()!;
        Assert.Equal(typeof(int), snapshot.Current.PageType);
        Assert.Equal(new SearchNavigationRequest("coldplay Yellow", AutoPlayFirst: false), snapshot.Current.Parameter);
        Assert.Equal(new SearchNavigationRequest("older", AutoPlayFirst: false), snapshot.BackStack[0].Parameter);
        Assert.Equal("detail", snapshot.BackStack[1].Parameter);
    }
}
