using System.Net;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Storage;

namespace Boombox.Playback;

/// <summary>Writes one complete track to a temp file, from the smart cache if possible.</summary>
public sealed class OfflineDownloader
{
    private const int ChunkSize = 1024 * 1024;

    private readonly IStreamResolver _network;
    private readonly StreamCacheRepository _cache;
    private readonly HttpClient _httpClient;
    private readonly Func<bool> _isOpusSupported;
    private readonly string _directory;

    /// <param name="network">The InnerTube resolver, not the tiered one: a download needs a URL.</param>
    public OfflineDownloader(
        IStreamResolver network,
        StreamCacheRepository cache,
        HttpClient httpClient,
        Func<bool> isOpusSupported,
        string directory)
    {
        _network = network;
        _cache = cache;
        _httpClient = httpClient;
        _isOpusSupported = isOpusSupported;
        _directory = directory;
    }

    /// <summary>The caller moves or deletes the returned temp file. It's deleted here on failure.</summary>
    /// <param name="refreshToken">Asks for a new PO token; used after a failed attempt.</param>
    public async Task<(ResolvedAudioStream Stream, string TempPath)> DownloadAsync(
        string videoId,
        AudioQuality quality,
        bool refreshToken,
        CancellationToken cancellationToken)
    {
        // Media Foundation can't play some of YouTube's fragmented MP4 files, and offline there is
        // no other format to fall back to, so Opus comes first whenever it can be decoded.
        var isOpusSupported = _isOpusSupported();
        var codec = isOpusSupported ? CodecPreference.OpusFirst : CodecPreference.AacFirst;
        var profile = new StreamProfile(quality, codec, isOpusSupported);

        Directory.CreateDirectory(_directory);
        var tempPath = Path.Combine(_directory, $"{Guid.NewGuid():N}{OfflineRepository.TempExtension}");
        try
        {
            if (_cache.TryGet(videoId, profile) is { Source: LocalFileStreamSource file } cached &&
                await TryCopyAsync(file.FilePath, tempPath, cached.ContentLength, cancellationToken).ConfigureAwait(false))
            {
                DiagLog.Write("Offline", $"Copied {videoId} itag={cached.Itag} from the smart cache");
                return (cached, tempPath);
            }

            var stream = await _network
                .ResolveAsync(videoId, quality, codec, forceRefresh: refreshToken, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (stream.Source is not DirectHttpStreamSource || stream.ContentLength <= 0)
            {
                throw new InvalidOperationException("No downloadable stream is available for this track.");
            }

            await DownloadToFileAsync(stream, profile, tempPath, cancellationToken).ConfigureAwait(false);
            DiagLog.Write("Offline", $"Downloaded {videoId} itag={stream.Itag} ({stream.ContentLength} bytes)");
            return (stream with { Profile = profile }, tempPath);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private async Task DownloadToFileAsync(
        ResolvedAudioStream stream,
        StreamProfile profile,
        string path,
        CancellationToken cancellationToken)
    {
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        for (long start = 0; start < stream.ContentLength; start += ChunkSize)
        {
            var end = Math.Min(start + ChunkSize, stream.ContentLength) - 1;
            var response = await SendAsync(stream, start, end, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            {
                // The URL expired. Only continue with the exact same file.
                response.Dispose();
                var refreshed = await _network
                    .ResolveAsync(stream.VideoId, profile.Quality, profile.Codec, stream.Itag, forceRefresh: true, cancellationToken)
                    .ConfigureAwait(false);
                if (refreshed.Itag != stream.Itag ||
                    refreshed.ContentLength != stream.ContentLength ||
                    refreshed.Source is not DirectHttpStreamSource)
                {
                    throw new InvalidOperationException("The audio file changed during the download.");
                }

                stream = refreshed;
                response = await SendAsync(stream, start, end, cancellationToken).ConfigureAwait(false);
            }

            using (response)
            {
                response.EnsureSuccessStatusCode();
                var isWholeFile = start == 0 && end == stream.ContentLength - 1;
                if (response.StatusCode != HttpStatusCode.PartialContent && !isWholeFile)
                {
                    throw new InvalidOperationException($"The server ignored the requested range ({(int)response.StatusCode}).");
                }

                var data = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                if (data.Length != end - start + 1)
                {
                    throw new InvalidOperationException($"Received {data.Length} bytes instead of {end - start + 1}.");
                }

                await output.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(ResolvedAudioStream stream, long start, long end, CancellationToken cancellationToken)
    {
        using var request = StreamRangeRequest.Create((DirectHttpStreamSource)stream.Source, start, end);
        return await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>False when the cached file can't be copied (e.g. just evicted); it's downloaded instead.</summary>
    private static async Task<bool> TryCopyAsync(string source, string target, long expectedLength, CancellationToken cancellationToken)
    {
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                if (output.Length == expectedLength)
                {
                    return true;
                }
            }
        }
        catch (IOException ex)
        {
            DiagLog.Write("Offline", $"Could not copy from the smart cache: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            DiagLog.Write("Offline", $"Could not copy from the smart cache: {ex.Message}");
        }

        TryDelete(target);
        return false;
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }
}
