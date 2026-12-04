namespace Boombox.ViewModels;

/// <summary>
/// The seek slider seeks on pointer release and on key up. A value set any other way (UI
/// Automation's RangeValue.SetValue: screen readers, voice control, test tools) used to change
/// the thumb only, until the next position update moved it back. This tells such a set apart from
/// the slider following playback.
/// </summary>
public static class SeekSliderPolicy
{
    /// <summary>Playback position updates and rounding never move the value this far from the bound position.</summary>
    public const double ToleranceSeconds = 1.0;

    /// <param name="sliderValue">The slider's value now (checked after the input that changed it was handled).</param>
    /// <param name="boundPositionSeconds">The view model's position the slider is bound to.</param>
    /// <param name="isUserScrubbing">A pointer drag or click is in progress; its release seeks.</param>
    /// <param name="isKeyAdjusting">An arrow / Page / Home / End key is held; its key up seeks.</param>
    public static bool IsExternalSeek(double sliderValue, double boundPositionSeconds, bool isUserScrubbing, bool isKeyAdjusting)
        => !isUserScrubbing &&
           !isKeyAdjusting &&
           double.IsFinite(sliderValue) &&
           Math.Abs(sliderValue - boundPositionSeconds) > ToleranceSeconds;
}
