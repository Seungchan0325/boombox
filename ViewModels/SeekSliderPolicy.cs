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

    /// <summary>
    /// Whether a playback update must move the slider's position before its maximum. A slider
    /// clamps its value whenever the maximum drops below it, and reports that as a value change;
    /// with the bound position not updated yet, that change looks like an outside seek. When the
    /// track changes to a shorter one (gapless roll-over, next track), that seek sent the new track
    /// to its end, so it was skipped right away. So the position goes first unless it lies past the
    /// current maximum, where setting it first would clamp it the same way.
    /// </summary>
    /// <param name="newPositionSeconds">The position about to be set (already clamped to the new duration).</param>
    /// <param name="currentMaximumSeconds">The duration the slider's maximum is bound to now.</param>
    public static bool SetPositionBeforeDuration(double newPositionSeconds, double currentMaximumSeconds)
        => newPositionSeconds <= currentMaximumSeconds;
}
