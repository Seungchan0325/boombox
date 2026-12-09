using Boombox.Core.Models;

namespace Boombox.Core;

/// <summary>
/// Data saver: while it is on, streams play at <see cref="AudioQuality.Low"/> and offline playlists are not
/// synced in the background. Songs already in the offline store or the stream cache still play as they are
/// (they cost no data), and downloads the user starts still run.
/// </summary>
public static class DataSaverPolicy
{
    /// <param name="isMeteredConnection">Windows reports the internet connection as metered, roaming or
    /// over/approaching its data limit.</param>
    public static bool IsActive(DataSaverMode mode, bool isMeteredConnection) => mode switch
    {
        DataSaverMode.Always => true,
        DataSaverMode.MeteredOnly => isMeteredConnection,
        _ => false
    };

    /// <summary>The quality to stream at: the user's choice, lowered to Low while data saver is on.</summary>
    public static AudioQuality EffectiveStreamingQuality(AudioQuality chosen, bool dataSaverActive)
        => dataSaverActive ? AudioQuality.Low : chosen;

    /// <summary>Whether a Windows connection-cost reading counts as metered.</summary>
    public static bool IsMetered(bool isUnrestricted, bool isRoaming, bool isOverDataLimit, bool isApproachingDataLimit)
        => !isUnrestricted || isRoaming || isOverDataLimit || isApproachingDataLimit;
}
