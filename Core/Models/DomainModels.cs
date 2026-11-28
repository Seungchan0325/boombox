namespace Boombox.Core.Models;

public sealed record ArtistRef(
    string Name,
    string? BrowseId = null);

public sealed record AlbumRef(
    string Title,
    string? BrowseId = null);

public sealed record Track(
    string VideoId,
    string Title,
    IReadOnlyList<ArtistRef> Artists,
    AlbumRef? Album = null,
    TimeSpan Duration = default,
    string? ThumbnailUrl = null,
    double? LoudnessDb = null,
    bool IsLiked = false,
    string? SetVideoId = null)
{
    public string ArtistsDisplay => Artists.Count > 0
        ? string.Join(", ", Artists.Select(static a => a.Name))
        : string.Empty;
}

public sealed record PlaylistSummary(
    string PlaylistId,
    string Title,
    string? Subtitle = null,
    string? ThumbnailUrl = null,
    int? TrackCount = null,
    bool IsOwned = false);

public enum AudioQuality
{
    High = 0,   // Premium 256 kbps (itag 141 / 774)
    Normal = 1, // ~128 kbps (itag 140 / 251)
    Low = 2     // ~50-70 kbps (itag 139 / 250 / 249)
}

public enum CodecPreference
{
    AacFirst = 0,
    OpusFirst = 1
}

public readonly record struct ByteRange(long Start, long End)
{
    public long Length => End >= Start ? (End - Start + 1) : 0;
}

public abstract record StreamSource;

public sealed record DirectHttpStreamSource(
    Uri Url,
    IReadOnlyDictionary<string, string>? Headers = null) : StreamSource;

public sealed record LocalFileStreamSource(
    string FilePath) : StreamSource;

public sealed record SabrUmpStreamSource(
    Uri ServerAbrStreamingUrl,
    string? VideoPlaybackUmpConfig = null) : StreamSource;

public sealed record ResolvedAudioStream(
    string VideoId,
    int Itag,
    string MimeType,
    long ContentLength,
    StreamSource Source,
    DateTimeOffset ExpiresAtUtc,
    ByteRange? InitRange = null,
    ByteRange? IndexRange = null,
    double? LoudnessDb = null,
    int? BitrateBps = null)
{
    public static readonly TimeSpan ProactiveRefreshMargin = TimeSpan.FromMinutes(15);

    public bool IsNearExpiry(DateTimeOffset utcNow)
        => ExpiresAtUtc - utcNow <= ProactiveRefreshMargin;
}
