using Boombox.Core.Models;

namespace Boombox.Playback;

/// <summary>
/// "AAC 우선" with YouTube's AAC streams: itags 141/140/139 are fragmented MP4 (<c>ftyp dash</c>,
/// empty <c>stco</c>/<c>stsz</c>) that Windows Media Foundation opens and ends at once
/// (docs/02-native-playback.md §3.3), from the network and from a downloaded file alike. The
/// engine then plays Opus instead. Once that has happened, later tracks in the session ask for
/// Opus straight away instead of downloading the AAC file first and failing again.
/// </summary>
public static class CodecFallbackPolicy
{
    /// <summary>The codec to resolve with, given the user's choice and what this session learned.</summary>
    public static CodecPreference Effective(CodecPreference preferred, bool aacFailedThisSession, bool isOpusSupported)
        => preferred == CodecPreference.AacFirst && aacFailedThisSession && isOpusSupported
            ? CodecPreference.OpusFirst
            : preferred;
}
