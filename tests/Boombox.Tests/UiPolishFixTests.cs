using Boombox.Core.Models;
using Boombox.Playback;
using Boombox.ViewModels;
using Xunit;

namespace Boombox.Tests;

/// <summary>Regression tests for the UI fixes from the 2026-12-04 QA (search, top card, stats, seek slider).</summary>
public sealed class UiPolishFixTests
{
    // --- Search box after Back ------------------------------------------------------------------

    [Fact]
    public void SearchBox_ShowsTheQueryOfTheSearchPageNavigatedBackTo()
    {
        Assert.Equal("Dua Lipa", SearchNavigationRequest.QueryForSearchBox(new SearchNavigationRequest("Dua Lipa")));

        // The back stack keeps the request without its one-shot auto-play; the query stays.
        var restored = new SearchNavigationRequest("aespa", AutoPlayFirst: true).WithoutOneShotActions();
        Assert.Equal("aespa", SearchNavigationRequest.QueryForSearchBox(restored));

        Assert.Null(SearchNavigationRequest.QueryForSearchBox(null));
        Assert.Null(SearchNavigationRequest.QueryForSearchBox("settings"));
    }

    // --- Top result card buttons ----------------------------------------------------------------

    [Fact]
    public void SongTopCard_DropsTheServersPlainPlayButton()
    {
        var actions = new[]
        {
            new CardAction("재생", PlaylistId: null, VideoId: "vid", Params: null, IconType: "PLAY_ARROW"),
            new CardAction("믹스", PlaylistId: "RDAMVMvid", VideoId: "vid", Params: "wAEB", IconType: "MIX"),
        };

        var shown = CardAction.BesidesPlayButton(actions, playButtonLabel: "재생").ToList();

        Assert.Equal(["믹스"], shown.Select(a => a.Label));
    }

    [Fact]
    public void ArtistTopCard_KeepsShuffleAndMix_AndDropsAnyPlayLabelledLikeOurs()
    {
        var actions = new[]
        {
            new CardAction("셔플", "RDAO1", null, null, "MUSIC_SHUFFLE"),
            new CardAction("믹스", "RDEM1", null, "wAEB", "MIX"),
            new CardAction("재생", "OLAK5uy", null, null, "PLAY_ARROW"),
        };

        Assert.Equal(["셔플", "믹스"], CardAction.BesidesPlayButton(actions, "열기").Take(2).Select(a => a.Label));
        Assert.DoesNotContain(CardAction.BesidesPlayButton(actions, "재생"), a => a.Label == "재생");
    }

    // --- Stats for nerds: normalization ---------------------------------------------------------

    [Fact]
    public void NormalizationStats_DifferBetweenOnAndOff()
    {
        // The QA track: -12.6 dB is quieter than the target, so normalization leaves it alone.
        Assert.Equal(NormalizationState.Off, VolumeNormalizationPolicy.Describe(-12.6, normalizationEnabled: false).State);
        Assert.Equal(NormalizationState.NotNeeded, VolumeNormalizationPolicy.Describe(-12.6, normalizationEnabled: true).State);
        Assert.Equal(NormalizationState.NoLoudnessData, VolumeNormalizationPolicy.Describe(null, normalizationEnabled: true).State);

        var (state, appliedDb) = VolumeNormalizationPolicy.Describe(6.0, normalizationEnabled: true);
        Assert.Equal(NormalizationState.Applied, state);
        Assert.Equal(-6.0, appliedDb, precision: 6);
        Assert.Equal(VolumeNormalizationPolicy.ComputeGain(6.0, true), Math.Pow(10, appliedDb / 20), precision: 9);
    }

    [Fact]
    public void NormalizationStats_ReportTheClampedGain()
    {
        // ComputeGain never goes below 0.1 (-20 dB).
        var (state, appliedDb) = VolumeNormalizationPolicy.Describe(30.0, normalizationEnabled: true);
        Assert.Equal(NormalizationState.Applied, state);
        Assert.Equal(-20.0, appliedDb, precision: 6);
    }

    // --- Seek slider: UI Automation SetValue ----------------------------------------------------

    [Fact]
    public void SeekSlider_ValueSetWithoutInput_Seeks()
        => Assert.True(SeekSliderPolicy.IsExternalSeek(sliderValue: 120, boundPositionSeconds: 30.4, isUserScrubbing: false, isKeyAdjusting: false));

    [Theory]
    [InlineData(30.6, 30.4, false, false)] // follows playback
    [InlineData(120, 30.4, true, false)]   // pointer drag: the release seeks
    [InlineData(35, 30.4, false, true)]    // arrow key held: the key up seeks
    [InlineData(double.NaN, 30.4, false, false)]
    public void SeekSlider_OtherValueChanges_DoNotSeekHere(double value, double bound, bool scrubbing, bool keyHeld)
        => Assert.False(SeekSliderPolicy.IsExternalSeek(value, bound, scrubbing, keyHeld));

    // --- Seek slider: track change to a shorter track ---------------------------------------------

    [Theory]
    [InlineData(0.2, 172.0)]   // gapless roll-over from 2:52 into a 2:30 track: position first
    [InlineData(172.0, 172.0)] // same track, at its end
    [InlineData(30.0, 200.0)]  // ordinary position update
    public void SeekSlider_PositionWithinCurrentMaximum_IsSetFirst(double newPosition, double currentMaximum)
        => Assert.True(SeekSliderPolicy.SetPositionBeforeDuration(newPosition, currentMaximum));

    [Fact]
    public void SeekSlider_PositionPastCurrentMaximum_WaitsForTheDuration()
        // Restoring 3:10 into a slider whose maximum is still the placeholder 1 s.
        => Assert.False(SeekSliderPolicy.SetPositionBeforeDuration(190.0, 1.0));

    [Fact]
    public void SeekSlider_OldOrderClampedValue_LookedLikeAnOutsideSeek()
    {
        // The regression: the maximum dropped to 150 first, the slider clamped 172 to 150 and
        // reported it while the bound position was 0 for the new track; that seeked to its end.
        Assert.True(SeekSliderPolicy.IsExternalSeek(sliderValue: 150, boundPositionSeconds: 0.2, isUserScrubbing: false, isKeyAdjusting: false));
        Assert.True(SeekSliderPolicy.SetPositionBeforeDuration(0.2, 172.0));
    }
}
