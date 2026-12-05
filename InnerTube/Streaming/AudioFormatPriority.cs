using Boombox.Core.Models;

namespace Boombox.InnerTube.Streaming;

/// <summary>Which audio formats (itags) to use for a <see cref="StreamProfile"/>, best first.</summary>
/// <remarks>
/// With Opus first every Opus itag (774/251/250/249) ranks above every AAC one (141/140/139): YouTube's AAC
/// is fragmented MP4 that Media Foundation opens and ends at once (see <c>CodecFallbackPolicy</c>), so on a
/// PC that plays Opus a lower Opus bitrate is still better than an AAC stream that doesn't play.
/// </remarks>
public static class AudioFormatPriority
{
    public static int[] GetItags(StreamProfile profile)
        => (profile.Quality, profile.Codec, profile.IsOpusSupported) switch
        {
            (AudioQuality.High, CodecPreference.OpusFirst, true) => [774, 251, 250, 249, 141, 140, 139],
            (AudioQuality.High, _, true) => [141, 774, 140, 251, 139, 250],
            (AudioQuality.High, _, false) => [141, 140, 139],
            (AudioQuality.Normal, CodecPreference.OpusFirst, true) => [251, 250, 249, 140, 139],
            (AudioQuality.Normal, _, true) => [140, 251, 139, 250],
            (AudioQuality.Normal, _, false) => [140, 139],
            (AudioQuality.Low, CodecPreference.OpusFirst, true) => [250, 249, 251, 139, 140],
            (AudioQuality.Low, _, true) => [139, 250, 249, 140],
            (AudioQuality.Low, _, false) => [139, 140],
            _ => [141, 140]
        };

    /// <summary>True when <paramref name="candidate"/> ranks above <paramref name="current"/>; unlisted itags rank last.</summary>
    public static bool IsBetter(StreamProfile profile, int candidate, int current)
    {
        var itags = GetItags(profile);
        var candidateRank = Array.IndexOf(itags, candidate);
        var currentRank = Array.IndexOf(itags, current);
        return candidateRank >= 0 && (currentRank < 0 || candidateRank < currentRank);
    }
}
