using Boombox.Core.Models;

namespace Boombox.Core.Abstractions;

public interface IAuthSessionProvider
{
    bool HasSession { get; }
    AuthBootstrapMetadata? Metadata { get; }
    event EventHandler? SessionInvalidated;

    Task<bool> TryRestoreSessionAsync(CancellationToken cancellationToken = default);
    Task<string?> BuildCookieHeaderAsync(Uri requestUri, CancellationToken cancellationToken = default);
    Task<string?> BuildAuthorizationHeaderAsync(Uri origin, CancellationToken cancellationToken = default);
    Task MergeResponseCookiesAsync(Uri requestUri, IEnumerable<string> setCookieHeaders, CancellationToken cancellationToken = default);
    Task SignOutAsync(CancellationToken cancellationToken = default);
}

public interface IPoTokenProvider
{
    Task<PoTokenResult?> GetGvsTokenAsync(bool forceRefresh = false, CancellationToken cancellationToken = default);

    /// <summary>The cached, still-valid token if one exists; never starts minting.</summary>
    PoTokenResult? TryGetCachedToken();

    void Invalidate();
}

public interface IPremiumEntitlementVerifier
{
    Task<PremiumVerificationResult> VerifyAsync(bool forceNetworkCheck = false, CancellationToken cancellationToken = default);
}

/// <remarks>
/// Browse/library/detail reads are served from a short-lived feed cache. Pass <c>bypassCache: true</c>
/// (e.g. for pull-to-refresh) to fetch fresh data; the fresh result replaces the cached entry.
/// </remarks>
public interface IInnerTubeClient
{
    Task<string> PostRawAsync(string endpoint, string requestBodyJson, string? queryParameters = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Track>> SearchSongsAsync(string query, CancellationToken cancellationToken = default);
    Task<BrowseFeedPage> SearchAsync(string query, string? filterParams = null, string? continuation = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchSuggestion>> GetSearchSuggestionsAsync(string input, CancellationToken cancellationToken = default);
    Task<BrowseFeedPage> GetHomeFeedAsync(string? moodParams = null, string? continuation = null, bool bypassCache = false, CancellationToken cancellationToken = default);
    Task<BrowseFeedPage> GetExploreFeedAsync(string? continuation = null, bool bypassCache = false, CancellationToken cancellationToken = default);
    Task<BrowseFeedPage> GetBrowseFeedAsync(string browseId, string? browseParams = null, string? continuation = null, bool bypassCache = false, CancellationToken cancellationToken = default);
    /// <summary>FEmusic_charts for a country (null = the account's default).</summary>
    Task<BrowseFeedPage> GetChartsAsync(string? countryCode, bool bypassCache = false, CancellationToken cancellationToken = default);
    /// <summary>A library page (FEmusic_liked_videos / _liked_playlists / _liked_albums / _library_corpus_*), sorted and paged.</summary>
    /// <summary>A browse continuation read as a feed page (playlist suggestions, refreshes).</summary>
    Task<BrowseFeedPage> GetBrowseContinuationAsync(string continuation, CancellationToken cancellationToken = default);
    /// <summary>Reloads a library page with a sort option's continuation.</summary>
    Task<BrowseFeedPage> GetLibraryReloadAsync(string reloadContinuation, CancellationToken cancellationToken = default);
    Task<BrowseFeedPage> GetLibraryFeedAsync(string browseId, string? sortParams = null, string? continuation = null, bool bypassCache = false, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlaylistSummary>> GetLibraryPlaylistsAsync(bool bypassCache = false, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BrowseItem>> GetLibraryAlbumsAsync(bool bypassCache = false, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BrowseItem>> GetLibraryArtistsAsync(bool bypassCache = false, CancellationToken cancellationToken = default);
    Task<CollectionDetail> GetCollectionDetailAsync(string browseId, string? continuation = null, bool bypassCache = false, CancellationToken cancellationToken = default);
    Task<ArtistDetail> GetArtistDetailAsync(string browseId, bool bypassCache = false, CancellationToken cancellationToken = default);
    /// <summary>Tracks of a playlist/album (or of explicit videos) via /music/get_queue.</summary>
    Task<IReadOnlyList<Track>> GetQueueTracksAsync(string? playlistId, IReadOnlyList<string>? videoIds = null, CancellationToken cancellationToken = default);
    Task<WatchNextQueueResult> GetWatchNextQueueAsync(string? videoId, string? playlistId = null, string? paramsToken = null, string? continuation = null, CancellationToken cancellationToken = default);
}

public interface IInnerTubeWriteClient
{
    Task<bool> SetTrackLikeStatusAsync(string videoId, LikeStatus status, CancellationToken cancellationToken = default);
    /// <summary>
    /// POST feedback (e.g. remove a search-history entry, toggle a library state). False if the
    /// server didn't apply it.
    /// </summary>
    Task<bool> SendFeedbackAsync(IReadOnlyList<string> feedbackTokens, CancellationToken cancellationToken = default);
    /// <summary>Saves an album/playlist to the library or removes it (header toggle endpoints).</summary>
    /// <summary>Replays a playlistEditEndpoint from the server (e.g. a playlist sort option).</summary>
    Task<bool> ApplyPlaylistEditEndpointAsync(string editEndpointJson, CancellationToken cancellationToken = default);
    Task<bool> SetCollectionSavedAsync(CollectionLibraryToggle toggle, bool save, CancellationToken cancellationToken = default);
    Task<bool> SetArtistSubscriptionAsync(string channelId, bool subscribe, string? paramsToken = null, CancellationToken cancellationToken = default);
    Task<string?> CreatePlaylistAsync(string title, string? description = null, string privacyStatus = "PRIVATE", IReadOnlyList<string>? videoIds = null, CancellationToken cancellationToken = default);
    /// <summary>Adds several tracks in one edit (tracks already in the playlist are skipped).</summary>
    Task<bool> AddTracksToPlaylistAsync(string playlistId, IReadOnlyList<string> videoIds, CancellationToken cancellationToken = default);
    Task<PlaylistEditResult> AddTrackToPlaylistAsync(string playlistId, string videoId, bool allowDuplicate = false, CancellationToken cancellationToken = default);
    Task<bool> RemoveTrackFromPlaylistAsync(string playlistId, string videoId, string setVideoId, CancellationToken cancellationToken = default);
    Task<bool> MoveTrackInPlaylistAsync(string playlistId, string setVideoId, string? successorSetVideoId, CancellationToken cancellationToken = default);
    Task<bool> UpdatePlaylistMetadataAsync(string playlistId, string? newTitle = null, string? newDescription = null, string? privacyStatus = null, CancellationToken cancellationToken = default);
    Task<bool> DeletePlaylistAsync(string playlistId, CancellationToken cancellationToken = default);
}

public interface IStreamResolver
{
    Task<ResolvedAudioStream> ResolveAsync(
        string videoId,
        AudioQuality quality,
        CodecPreference codecPreference,
        int? exactItag = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);
}

public interface IAudioPlaybackEngine : IAsyncDisposable
{
    PlaybackSnapshot CurrentSnapshot { get; }

    /// <summary>Live playback position read from the player (finer than snapshot ticks; for lyric sync).</summary>
    TimeSpan CurrentPosition { get; }
    event EventHandler<PlaybackSnapshot>? SnapshotChanged;

    Task PlayTrackAsync(Track track, CancellationToken cancellationToken = default);
    Task PlayPauseToggleAsync(CancellationToken cancellationToken = default);
    Task PlayAsync(CancellationToken cancellationToken = default);
    Task PauseAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
    Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default);
    Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default);
    Task SetMutedAsync(bool isMuted, CancellationToken cancellationToken = default);
    Task SetAudioDeviceAsync(string? deviceId, CancellationToken cancellationToken = default);
}

public interface IQueueService
{
    IReadOnlyList<Track> Items { get; }
    int CurrentIndex { get; }
    Track? CurrentTrack { get; }
    Track? NextTrack { get; }
    bool IsShuffleEnabled { get; }
    RepeatMode RepeatMode { get; }
    bool CanGoPrevious { get; }
    bool CanGoNext { get; }

    /// <summary>Off: the queue stops at its end instead of continuing with similar tracks.</summary>
    bool IsAutoplayEnabled { get; set; }

    /// <summary>Where the queue came from (album, playlist or mix), when known.</summary>
    string? QueueSourceTitle { get; }

    /// <summary>Radio tuner chips for the current queue (empty for plain albums/playlists).</summary>
    IReadOnlyList<QueueChip> QueueChips { get; }
    event EventHandler? QueueChanged;

    void SetQueueSource(string? title);

    /// <summary>Keeps the current track and replaces what follows with the chip's radio.</summary>
    Task ApplyQueueChipAsync(QueueChip chip, CancellationToken cancellationToken = default);

    /// <param name="sourcePlaylistId">
    /// The album's or playlist's id: autoplay then continues with its radio instead of the last track's.
    /// </param>
    /// <param name="loadRemaining">
    /// For an album or playlist whose list isn't fully loaded yet: fetches the tracks after
    /// <paramref name="tracks"/>. Playback starts right away; they're added when they arrive, and
    /// reaching the end of the queue waits for them before autoplay continues with radio.
    /// </param>
    /// <param name="shuffleRemaining">Shuffle play: the late tracks are scattered among the upcoming ones.</param>
    Task SetQueueAsync(
        IReadOnlyList<Track> tracks,
        int startIndex = 0,
        string? sourcePlaylistId = null,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task<IReadOnlyList<Track>>>? loadRemaining = null,
        bool shuffleRemaining = false);
    Task PlaySingleTrackAsync(Track track, bool startRadio = true, CancellationToken cancellationToken = default);

    /// <summary>Loads a mix/radio (RD… playlist) through /next and plays it, continuing as radio.</summary>
    Task PlayMixAsync(string playlistId, string? seedVideoId = null, string? paramsToken = null, CancellationToken cancellationToken = default);
    Task PlayAtIndexAsync(int index, CancellationToken cancellationToken = default);
    Task EnqueueNextAsync(Track track, CancellationToken cancellationToken = default);
    Task EnqueueLastAsync(Track track, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts several tracks after the current one (or at the end with <paramref name="playNext"/>
    /// false) in their order, as one queue change. Into an empty queue the first of them starts.
    /// </summary>
    Task EnqueueRangeAsync(IReadOnlyList<Track> tracks, bool playNext, CancellationToken cancellationToken = default);
    Task MoveAsync(int oldIndex, int newIndex, CancellationToken cancellationToken = default);
    Task RemoveAtAsync(int index, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
    Task NextAsync(CancellationToken cancellationToken = default);
    Task PreviousAsync(CancellationToken cancellationToken = default);
    Task ToggleShuffleAsync(CancellationToken cancellationToken = default);
    Task CycleRepeatModeAsync(CancellationToken cancellationToken = default);
    Task RestorePersistedStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Completes once the saved queue has been loaded (or there was none).</summary>
    Task StateRestored { get; }
    Task SavePersistedStateAsync(CancellationToken cancellationToken = default);
    void UpdateTrackLikeState(string videoId, bool isLiked);
}

public interface ILyricsService
{
    Task<LyricsDocument?> GetLyricsAsync(Track track, CancellationToken cancellationToken = default);
}

public interface ICacheStore
{
    ResolvedAudioStream? TryGet(string videoId, StreamProfile profile);
    Task<long> GetTotalSizeBytesAsync(CancellationToken cancellationToken = default);
    Task ClearSmartCacheAsync(CancellationToken cancellationToken = default);
}

public interface IOfflineSyncService
{
    void Start();
    void Stop();
    Task PinTrackAsync(Track track);
    Task UnpinTrackAsync(string videoId);
    Task<OfflineCollectionSnapshot> LoadCollectionAsync(string browseId, CancellationToken cancellationToken = default);
    Task SaveCollectionAsync(OfflineCollectionSnapshot snapshot);
    Task RemoveCollectionAsync(string browseId);
    Task RetryFailedAsync();
    Task<OfflineSyncResult> SyncOfflinePlaylistsAsync(CancellationToken cancellationToken = default);
}

public interface IIdleMemoryController
{
    bool IsHiddenInTray { get; }
    bool IsStage2Unloaded { get; }
    void EnterTrayStage1();
    void RestoreFromTray();
}
