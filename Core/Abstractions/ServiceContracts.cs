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
    void Invalidate();
}

public interface IPremiumEntitlementVerifier
{
    Task<PremiumVerificationResult> VerifyAsync(bool forceNetworkCheck = false, CancellationToken cancellationToken = default);
}

public interface IInnerTubeClient
{
    Task<string> PostRawAsync(string endpoint, string requestBodyJson, string? queryParameters = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Track>> SearchSongsAsync(string query, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> GetSearchSuggestionsAsync(string input, CancellationToken cancellationToken = default);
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
    bool IsShuffleEnabled { get; }
    RepeatMode RepeatMode { get; }
    event EventHandler? QueueChanged;

    Task SetQueueAsync(IReadOnlyList<Track> tracks, int startIndex = 0, CancellationToken cancellationToken = default);
    Task EnqueueNextAsync(Track track, CancellationToken cancellationToken = default);
    Task EnqueueLastAsync(Track track, CancellationToken cancellationToken = default);
    Task MoveAsync(int oldIndex, int newIndex, CancellationToken cancellationToken = default);
    Task RemoveAtAsync(int index, CancellationToken cancellationToken = default);
    Task NextAsync(CancellationToken cancellationToken = default);
    Task PreviousAsync(CancellationToken cancellationToken = default);
}

public interface ILyricsService
{
    Task<LyricsDocument?> GetLyricsAsync(Track track, CancellationToken cancellationToken = default);
}

public interface ICacheStore
{
    Task<string?> TryGetCompleteFilePathAsync(string videoId, int? preferredItag = null, CancellationToken cancellationToken = default);
    Task<long> GetTotalSizeBytesAsync(CancellationToken cancellationToken = default);
    Task ClearSmartCacheAsync(CancellationToken cancellationToken = default);
}

public interface IOfflineSyncService
{
    Task<string?> TryGetOfflineFilePathAsync(string videoId, CancellationToken cancellationToken = default);
    Task PinTrackAsync(Track track, CancellationToken cancellationToken = default);
    Task UnpinTrackAsync(string videoId, CancellationToken cancellationToken = default);
    Task SyncOfflinePlaylistsAsync(CancellationToken cancellationToken = default);
}

public interface IIdleMemoryController
{
    bool IsHiddenInTray { get; }
    bool IsStage2Unloaded { get; }
    void EnterTrayStage1();
    void RestoreFromTray();
}
