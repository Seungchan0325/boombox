using Boombox.Core.Models;

namespace Boombox.ViewModels;

/// <summary>
/// The stats window's "Source" line. It used to print the record's type name for anything but a
/// local file, so a streamed track showed the internal name (`DirectHttp`) untranslated.
/// </summary>
public static class StreamSourceLabel
{
    /// <summary>The resource key that names where <paramref name="source"/> plays from.</summary>
    public static string ResourceKey(StreamSource source) => source switch
    {
        LocalFileStreamSource { IsOffline: true } => "Stats_SourceOffline",
        LocalFileStreamSource => "Stats_SourceCache",
        _ => "Stats_SourceStreaming",
    };
}
