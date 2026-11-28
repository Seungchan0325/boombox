namespace Boombox.Playback;

public static class VolumeNormalizationPolicy
{
    public static double ComputeGain(double? loudnessDb, bool normalizationEnabled)
    {
        if (!normalizationEnabled || !loudnessDb.HasValue || double.IsNaN(loudnessDb.Value) || double.IsInfinity(loudnessDb.Value))
        {
            return 1.0;
        }

        // Only attenuate tracks louder than YouTube's target (-14 LUFS -> loudnessDb > 0) to prevent clipping.
        if (loudnessDb.Value <= 0.0)
        {
            return 1.0;
        }

        var gain = Math.Pow(10.0, -loudnessDb.Value / 20.0);
        return Math.Clamp(gain, 0.1, 1.0);
    }

    public static double ComputeEffectiveVolume(double userVolume, double? loudnessDb, bool normalizationEnabled)
    {
        var clampedUser = Math.Clamp(userVolume, 0.0, 1.0);
        var gain = ComputeGain(loudnessDb, normalizationEnabled);
        return Math.Clamp(clampedUser * gain, 0.0, 1.0);
    }
}
