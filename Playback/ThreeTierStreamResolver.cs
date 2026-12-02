using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.InnerTube.Streaming;
using Boombox.Storage;

namespace Boombox.Playback;

/// <summary>
/// Resolves a track from local storage before the network (02-native-playback.md §2.3):
/// Tier 1 is the tracks saved for offline use, Tier 2 the smart cache and Tier 3 InnerTube.
/// </summary>
/// <remarks>
/// <c>forceRefresh</c> and <c>exactItag</c> requests refresh a streaming URL, so they always use the network.
/// </remarks>
public sealed class ThreeTierStreamResolver : IStreamResolver
{
    private readonly IStreamResolver _network;
    private readonly OfflineRepository _offline;
    private readonly StreamCacheRepository _cache;
    private readonly Func<bool> _isOpusSupported;

    public ThreeTierStreamResolver(
        IStreamResolver network,
        OfflineRepository offline,
        StreamCacheRepository cache,
        Func<bool> isOpusSupported)
    {
        _network = network;
        _offline = offline;
        _cache = cache;
        _isOpusSupported = isOpusSupported;
    }

    public async Task<ResolvedAudioStream> ResolveAsync(
        string videoId,
        AudioQuality quality,
        CodecPreference codecPreference,
        int? exactItag = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (exactItag is not null)
        {
            return await _network
                .ResolveAsync(videoId, quality, codecPreference, exactItag, forceRefresh, cancellationToken)
                .ConfigureAwait(false);
        }

        var profile = new StreamProfile(quality, codecPreference, _isOpusSupported());
        if (!forceRefresh)
        {
            // SQLite and file checks; the caller may be on the UI thread.
            // An offline file plays whatever the streaming quality is: the user chose to save it.
            var local = await Task.Run(
                () => _offline.TryGet(videoId, profile.IsOpusSupported) ?? _cache.TryGet(videoId, profile),
                cancellationToken).ConfigureAwait(false);
            if (local is { Source: LocalFileStreamSource file })
            {
                DiagLog.Write(file.IsOffline ? "Offline" : "Cache", $"Hit {videoId} itag={local.Itag}");
                PerfLog.Write("Play", $"{videoId} {(file.IsOffline ? "offline file" : "smart cache")} hit");
                return local;
            }
        }

        var resolved = await _network
            .ResolveAsync(videoId, quality, codecPreference, exactItag: null, forceRefresh, cancellationToken)
            .ConfigureAwait(false);

        // Remember what was asked for, so the finished download is only reused for the same request.
        return resolved with { Profile = profile };
    }

    /// <summary>
    /// A local file failed to open or play: stop using it. A smart cache entry is dropped; an offline
    /// file is kept until it has been downloaded again.
    /// </summary>
    public void ReportUnusable(ResolvedAudioStream stream)
    {
        if (stream.Source is LocalFileStreamSource { IsOffline: true })
        {
            _offline.RequestRedownload(stream.VideoId);
        }
        else
        {
            _cache.Invalidate(stream.VideoId, stream.Itag);
        }
    }

    /// <summary>
    /// For a track already playing from a local file: gets the URLs that record it in the YouTube Music
    /// history. If the server now offers a better format than the smart cache has, the next play
    /// streams that instead.
    /// Returns null when the network is unavailable.
    /// </summary>
    public async Task<PlaybackTrackingUrls?> RevalidateAsync(ResolvedAudioStream cached, CancellationToken cancellationToken = default)
    {
        if (cached.Profile is not { } profile)
        {
            return null;
        }

        try
        {
            var latest = await _network
                .ResolveAsync(cached.VideoId, profile.Quality, profile.Codec, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (cached.Source is LocalFileStreamSource { IsOffline: false } &&
                latest.Source is DirectHttpStreamSource &&
                AudioFormatPriority.IsBetter(profile, latest.Itag, cached.Itag))
            {
                _cache.MarkStale(cached.VideoId, cached.Itag);
            }

            return latest.TrackingUrls;
        }
        catch (Exception ex)
        {
            DiagLog.Write("Cache", $"Revalidation skipped for {cached.VideoId}: {ex.Message}");
            return null;
        }
    }
}
