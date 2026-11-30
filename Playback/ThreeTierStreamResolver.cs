using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.InnerTube.Streaming;
using Boombox.Storage;

namespace Boombox.Playback;

/// <summary>
/// Resolves a track from local storage before the network (02-native-playback.md §2.3):
/// Tier 2 is the smart cache, Tier 3 is InnerTube. (Tier 1, offline downloads, isn't implemented yet.)
/// </summary>
/// <remarks>
/// <c>forceRefresh</c> and <c>exactItag</c> requests refresh a streaming URL, so they always use the network.
/// </remarks>
public sealed class ThreeTierStreamResolver : IStreamResolver
{
    private readonly IStreamResolver _network;
    private readonly StreamCacheRepository _cache;
    private readonly Func<bool> _isOpusSupported;

    public ThreeTierStreamResolver(IStreamResolver network, StreamCacheRepository cache, Func<bool> isOpusSupported)
    {
        _network = network;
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
            var cached = await Task.Run(() => _cache.TryGet(videoId, profile), cancellationToken).ConfigureAwait(false);
            if (cached is not null)
            {
                DiagLog.Write("Cache", $"Hit {videoId} itag={cached.Itag}");
                return cached;
            }
        }

        var resolved = await _network
            .ResolveAsync(videoId, quality, codecPreference, exactItag: null, forceRefresh, cancellationToken)
            .ConfigureAwait(false);

        // Remember what was asked for, so the finished download is only reused for the same request.
        return resolved with { Profile = profile };
    }

    /// <summary>
    /// For a track already playing from the cache: gets the URLs that record it in the YouTube Music
    /// history and, if the server now offers a better format, has the next play stream that instead.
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

            if (latest.Source is DirectHttpStreamSource && AudioFormatPriority.IsBetter(profile, latest.Itag, cached.Itag))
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
