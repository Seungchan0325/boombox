namespace Boombox.Playback;

/// <summary>What normalization does to the current track, for "전문 통계".</summary>
public enum NormalizationState
{
    /// <summary>Turned off in Settings.</summary>
    Off,

    /// <summary>On, but the stream carries no loudness value.</summary>
    NoLoudnessData,

    /// <summary>On, but the track is at or below the target, and only louder tracks are turned down.</summary>
    NotNeeded,

    /// <summary>On and turning this track down.</summary>
    Applied
}

public static class VolumeNormalizationPolicy
{
    /// <summary>
    /// Whether normalization changes this track's volume, and by how much (dB, ≤ 0). Same inputs as
    /// <see cref="ComputeGain"/>, so the stats show what the player actually does.
    /// </summary>
    public static (NormalizationState State, double AppliedDb) Describe(double? loudnessDb, bool normalizationEnabled)
    {
        if (!normalizationEnabled)
        {
            return (NormalizationState.Off, 0);
        }

        if (!loudnessDb.HasValue || double.IsNaN(loudnessDb.Value) || double.IsInfinity(loudnessDb.Value))
        {
            return (NormalizationState.NoLoudnessData, 0);
        }

        var gain = ComputeGain(loudnessDb, normalizationEnabled);
        return gain < 1.0
            ? (NormalizationState.Applied, 20.0 * Math.Log10(gain))
            : (NormalizationState.NotNeeded, 0);
    }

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
