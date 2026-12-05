using Boombox.Core.Models;

namespace Boombox.InnerTube.Lyrics;

/// <summary>When the lyrics view may start looking up the playing track's lyrics.</summary>
public static class LyricsLookupTiming
{
    /// <summary>
    /// False while a track whose length nobody knows yet (feed cards carry none) is still opening:
    /// a lookup without the length can't accept an LRCLIB search match (LyricsMatching) and would
    /// cache a worse answer, and the player reports the real length once the track has opened.
    /// Any other state (playing, paused, failed, a restored track) looks up with what is known.
    /// </summary>
    public static bool CanLookUp(PlaybackSnapshot snapshot)
        => snapshot.CurrentTrack is not { } track ||
           track.Duration > TimeSpan.Zero ||
           snapshot.Duration > TimeSpan.Zero ||
           snapshot.Status != PlaybackStatus.Opening;
}
