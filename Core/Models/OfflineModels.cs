namespace Boombox.Core.Models;

/// <summary>Stored in offline_tracks.state: keep the numbers stable.</summary>
public enum OfflineTrackState
{
    Queued = 0,
    Downloading = 1,
    Completed = 2,
    Failed = 3,

    /// <summary>Greyed out by YouTube Music; queued when a sync finds it available again.</summary>
    Unavailable = 4
}

public sealed record OfflineTrack(
    Track Track,
    OfflineTrackState State,
    bool IsPinned,
    long SizeBytes,
    string? LastError);

/// <param name="BrowseId">"VL…" for playlists ("VLLM" = liked songs), "MPREb_…" for albums.</param>
/// <param name="AccountKey">
/// The account it was saved with. "VLLM" means a different list for each account, so a collection
/// is only synced while the same account is signed in.
/// </param>
public sealed record OfflineCollection(
    string BrowseId,
    string Title,
    string? ThumbnailUrl,
    bool AutoSync,
    string? AccountKey)
{
    public DateTimeOffset LastSyncedUtc { get; init; }
    public int TrackCount { get; init; }
    public int CompletedCount { get; init; }
}

/// <summary>A collection whose every page has been read.</summary>
public sealed record OfflineCollectionSnapshot(OfflineCollection Collection, IReadOnlyList<Track> Tracks);

public sealed record OfflineDownloadJob(Track Track, int Attempts);

public sealed record OfflineSyncResult(int Synced, int SkippedOtherAccount, int Failed);
