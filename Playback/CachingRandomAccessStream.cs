using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Microsoft.Win32.SafeHandles;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Streams;
using WinRT;

namespace Boombox.Playback;

/// <summary>
/// AOT-safe WinRT IRandomAccessStream bridging Media Foundation range reads to 256 KiB chunked HTTP Range requests
/// backed by a sparse LocalCache file, with proactive expiry refresh and transparent 403/410 recovery.
/// </summary>
[GeneratedWinRTExposedType]
public sealed partial class CachingRandomAccessStream : IRandomAccessStream
{
    private readonly CachingStreamBacking _backing;
    private ulong _position;
    private int _disposed;

    public CachingRandomAccessStream(
        ResolvedAudioStream initialStream,
        HttpClient httpClient,
        IStreamResolver streamResolver,
        AudioQuality quality,
        CodecPreference codecPreference)
    {
        _backing = new CachingStreamBacking(initialStream, httpClient, streamResolver, quality, codecPreference);
    }

    private CachingRandomAccessStream(CachingStreamBacking backing)
    {
        _backing = backing;
        _backing.AddRef();
    }

    public bool CanRead => true;
    public bool CanWrite => false;
    public ulong Position => _position;

    public ulong Size
    {
        get => (ulong)_backing.ContentLength;
        set => throw new NotSupportedException("Stream is read-only.");
    }

    public void Seek(ulong position)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _position = position;
    }

    public IRandomAccessStream CloneStream()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        // Official WinRT contract: cloned stream starts at position 0 with independent cursor & lifetime.
        return new CachingRandomAccessStream(_backing);
    }

    public IInputStream GetInputStreamAt(ulong position)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new OffsetInputStream(_backing, position);
    }

    public IOutputStream GetOutputStreamAt(ulong position)
        => throw new NotSupportedException("Stream is read-only.");

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
        IBuffer buffer,
        uint count,
        InputStreamOptions options)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var startPosition = _position;

        return AsyncInfo.Run<IBuffer, uint>(async (ct, progress) =>
        {
            var bytesRead = await _backing
                .ReadAtAsync(startPosition, buffer, count, options, ct)
                .ConfigureAwait(false);

            _position = startPosition + (ulong)bytesRead;
            progress.Report((uint)bytesRead);
            return buffer;
        });
    }

    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer)
        => throw new NotSupportedException("Stream is read-only.");

    public IAsyncOperation<bool> FlushAsync()
        => AsyncInfo.Run(_ => Task.FromResult(true));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _backing.Release();
        }
    }

    [GeneratedWinRTExposedType]
    private sealed partial class OffsetInputStream : IInputStream
    {
        private readonly CachingStreamBacking _backing;
        private ulong _position;
        private int _disposed;

        public OffsetInputStream(CachingStreamBacking backing, ulong position)
        {
            _backing = backing;
            _backing.AddRef();
            _position = position;
        }

        public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
            IBuffer buffer,
            uint count,
            InputStreamOptions options)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var startPosition = _position;

            return AsyncInfo.Run<IBuffer, uint>(async (ct, progress) =>
            {
                var bytesRead = await _backing
                    .ReadAtAsync(startPosition, buffer, count, options, ct)
                    .ConfigureAwait(false);

                _position = startPosition + (ulong)bytesRead;
                progress.Report((uint)bytesRead);
                return buffer;
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _backing.Release();
            }
        }
    }
}

internal sealed class CachingStreamBacking
{
    public const int ChunkSize = 256 * 1024; // 256 KiB aligned HTTP Range chunks

    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36 Edg/136.0.0.0";

    private readonly HttpClient _httpClient;
    private readonly IStreamResolver _streamResolver;
    private readonly AudioQuality _quality;
    private readonly CodecPreference _codecPreference;
    private readonly string _tempFilePath;
    private readonly SafeFileHandle _fileHandle;
    private readonly bool[] _chunkReady;
    private readonly ConcurrentDictionary<int, Task> _inFlightChunks = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    private ResolvedAudioStream _current;
    private int _refCount = 1;
    private int _disposed;
    private DateTimeOffset _lastRefreshUtc;

    public CachingStreamBacking(
        ResolvedAudioStream initialStream,
        HttpClient httpClient,
        IStreamResolver streamResolver,
        AudioQuality quality,
        CodecPreference codecPreference)
    {
        if (initialStream.Source is not DirectHttpStreamSource)
        {
            throw new ArgumentException("CachingStreamBacking requires DirectHttpStreamSource.", nameof(initialStream));
        }

        if (initialStream.ContentLength <= 0)
        {
            throw new ArgumentException("ResolvedAudioStream must have a positive ContentLength.", nameof(initialStream));
        }

        _current = initialStream;
        _httpClient = httpClient;
        _streamResolver = streamResolver;
        _quality = quality;
        _codecPreference = codecPreference;

        var chunkCount = (int)((initialStream.ContentLength + ChunkSize - 1) / ChunkSize);
        _chunkReady = new bool[chunkCount];

        var streamsDir = Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "streams");
        Directory.CreateDirectory(streamsDir);
        _tempFilePath = Path.Combine(streamsDir, $"active_{initialStream.VideoId}_{initialStream.Itag}_{Guid.NewGuid():N}.part");
        _fileHandle = File.OpenHandle(
            _tempFilePath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.Read,
            FileOptions.Asynchronous | FileOptions.RandomAccess,
            preallocationSize: 0);

        // Pre-warm chunk 0 (initRange + sidx/EBML header) and tail indexRange chunk for instant seek.
        _ = PrefetchChunkFireAndForget(0);
        if (initialStream.IndexRange is { End: > 0 } idx && idx.Start >= ChunkSize)
        {
            var indexChunk = (int)(idx.Start / ChunkSize);
            _ = PrefetchChunkFireAndForget(indexChunk);
        }
    }

    public long ContentLength => _current.ContentLength;

    public void AddRef()
    {
        Interlocked.Increment(ref _refCount);
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _refCount) == 0 &&
            Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _fileHandle.Dispose(); } catch { }
            try
            {
                if (File.Exists(_tempFilePath))
                {
                    File.Delete(_tempFilePath);
                }
            }
            catch
            {
                // Best-effort temp file cleanup.
            }
        }
    }

    public async Task<int> ReadAtAsync(
        ulong position,
        IBuffer destination,
        uint requestedCount,
        InputStreamOptions options,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            destination.Length = 0;
            return 0;
        }

        if (position >= (ulong)_current.ContentLength || requestedCount == 0)
        {
            destination.Length = 0;
            return 0;
        }

        var maxReadable = (int)Math.Min(
            Math.Min(requestedCount, destination.Capacity),
            (ulong)_current.ContentLength - position);

        if (maxReadable <= 0)
        {
            destination.Length = 0;
            return 0;
        }

        var tempBuffer = new byte[maxReadable];
        var totalRead = 0;
        var currentOffset = (long)position;

        while (totalRead < maxReadable)
        {
            var chunkIndex = (int)(currentOffset / ChunkSize);
            await EnsureChunkLoadedAsync(chunkIndex, cancellationToken).ConfigureAwait(false);

            // Schedule read-ahead for the next 2 chunks to eliminate stalls.
            if (chunkIndex + 1 < _chunkReady.Length)
            {
                _ = PrefetchChunkFireAndForget(chunkIndex + 1);
            }
            if (chunkIndex + 2 < _chunkReady.Length)
            {
                _ = PrefetchChunkFireAndForget(chunkIndex + 2);
            }

            var chunkEndOffset = Math.Min((long)(chunkIndex + 1) * ChunkSize, _current.ContentLength);
            var availableInChunk = (int)Math.Min(chunkEndOffset - currentOffset, maxReadable - totalRead);

            var readNow = await RandomAccess
                .ReadAsync(_fileHandle, tempBuffer.AsMemory(totalRead, availableInChunk), currentOffset, cancellationToken)
                .ConfigureAwait(false);

            if (readNow <= 0)
            {
                break;
            }

            totalRead += readNow;
            currentOffset += readNow;

            if (options.HasFlag(InputStreamOptions.Partial))
            {
                break;
            }
        }

        tempBuffer.CopyTo(0, destination, 0, totalRead);
        // CRITICAL: WindowsRuntimeBufferExtensions.CopyTo does NOT update destination.Length!
        destination.Length = (uint)totalRead;
        return totalRead;
    }

    private Task PrefetchChunkFireAndForget(int chunkIndex)
    {
        if (Volatile.Read(ref _disposed) != 0 || chunkIndex < 0 || chunkIndex >= _chunkReady.Length || Volatile.Read(ref _chunkReady[chunkIndex]))
        {
            return Task.CompletedTask;
        }

        return Task.Run(async () =>
        {
            try
            {
                await EnsureChunkLoadedAsync(chunkIndex, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Read-ahead errors will be retried on actual demand read.
            }
        });
    }

    private Task EnsureChunkLoadedAsync(int chunkIndex, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _chunkReady[chunkIndex]))
        {
            return Task.CompletedTask;
        }

        var fetchTask = _inFlightChunks.GetOrAdd(chunkIndex, idx => FetchAndStoreChunkAsync(idx));
        return fetchTask.WaitAsync(cancellationToken);
    }

    private async Task FetchAndStoreChunkAsync(int chunkIndex)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _chunkReady[chunkIndex]))
            {
                return;
            }

            var rangeStart = (long)chunkIndex * ChunkSize;
            var rangeEnd = Math.Min(rangeStart + ChunkSize - 1, _current.ContentLength - 1);

            // Proactive URL refresh before 6h expiry.
            if (_current.IsNearExpiry(DateTimeOffset.UtcNow))
            {
                await RefreshStreamUrlAsync(CancellationToken.None).ConfigureAwait(false);
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var current = _current;
                if (current.Source is not DirectHttpStreamSource httpSource)
                {
                    throw new InvalidOperationException("Refreshed stream source is no longer DirectHttp.");
                }

                using var req = new HttpRequestMessage(HttpMethod.Get, httpSource.Url);
                req.Headers.Range = new RangeHeaderValue(rangeStart, rangeEnd);
                req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
                req.Headers.TryAddWithoutValidation("Origin", "https://music.youtube.com");
                req.Headers.TryAddWithoutValidation("Referer", "https://music.youtube.com/");

                using var res = await _httpClient
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None)
                    .ConfigureAwait(false);

                Boombox.Core.DiagLog.Write("Stream", $"Chunk {chunkIndex} attempt={attempt} HTTP {(int)res.StatusCode} ({res.StatusCode}) range={rangeStart}-{rangeEnd}");

                if (res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone && attempt == 0)
                {
                    await RefreshStreamUrlAsync(CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                res.EnsureSuccessStatusCode();
                var data = await res.Content.ReadAsByteArrayAsync(CancellationToken.None).ConfigureAwait(false);
                Boombox.Core.DiagLog.Write("Stream", $"Chunk {chunkIndex} downloaded {data.Length} bytes");

                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                await RandomAccess.WriteAsync(_fileHandle, data, rangeStart, CancellationToken.None).ConfigureAwait(false);
                Volatile.Write(ref _chunkReady[chunkIndex], true);
                return;
            }
        }
        finally
        {
            _inFlightChunks.TryRemove(chunkIndex, out _);
        }
    }

    private async Task RefreshStreamUrlAsync(CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (DateTimeOffset.UtcNow - _lastRefreshUtc < TimeSpan.FromSeconds(15))
            {
                return;
            }

            _lastRefreshUtc = DateTimeOffset.UtcNow;
            var refreshed = await _streamResolver.ResolveAsync(
                _current.VideoId,
                _quality,
                _codecPreference,
                exactItag: _current.Itag,
                forceRefresh: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (refreshed.Itag != _current.Itag || refreshed.ContentLength != _current.ContentLength)
            {
                throw new InvalidOperationException(
                    $"Stream topology changed during refresh (itag {_current.Itag}->{refreshed.Itag}, len {_current.ContentLength}->{refreshed.ContentLength}).");
            }

            _current = refreshed;
        }
        finally
        {
            _refreshGate.Release();
        }
    }
}
