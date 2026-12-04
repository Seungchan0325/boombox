using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices.WindowsRuntime;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Storage;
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
/// <remarks>
/// Media Foundation may call <see cref="Seek"/> while a read is in flight and may queue reads back to back.
/// Reads on one stream instance are serialized, each read starts at the cursor as it is when the read
/// actually begins, and a read only advances the cursor if no Seek happened while it was running.
/// Clones have their own cursor and gate, so they still read in parallel.
/// </remarks>
[GeneratedWinRTExposedType]
public sealed partial class CachingRandomAccessStream : IRandomAccessStream
{
    private readonly CachingStreamBacking _backing;
    private readonly StreamCursor _cursor = new();
    private int _disposed;

    public CachingRandomAccessStream(
        ResolvedAudioStream initialStream,
        HttpClient httpClient,
        IStreamResolver streamResolver,
        AudioQuality quality,
        CodecPreference codecPreference,
        StreamCacheRepository? cache = null)
    {
        _backing = new CachingStreamBacking(initialStream, httpClient, streamResolver, quality, codecPreference, cache);
    }

    private CachingRandomAccessStream(CachingStreamBacking backing)
    {
        _backing = backing;
        _backing.AddRef();
    }

    public bool CanRead => true;
    public bool CanWrite => false;
    public ulong Position => _cursor.Position;

    /// <summary>The file turned out unplayable: don't copy it to the smart cache when it completes.</summary>
    public void DoNotCache() => _backing.DoNotCache();

    public ulong Size
    {
        get => (ulong)_backing.ContentLength;
        set => throw new NotSupportedException("Stream is read-only.");
    }

    /// <summary>Deletes stream cache files left behind by a previous process.</summary>
    public static void SweepOrphanedCacheFiles() => CachingStreamBacking.SweepOrphanedFiles();

    /// <summary>
    /// The last error that kept a chunk from downloading (HTTP status, timeout, a refresh the server
    /// refused). Media Foundation only reports a generic network error; this says why.
    /// </summary>
    public Exception? LastFetchError => _backing.LastFetchError;

    public void Seek(ulong position)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _cursor.Seek(position);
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
        return _cursor.ReadAsync(_backing, buffer, count, options);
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
        private readonly StreamCursor _cursor = new();
        private int _disposed;

        public OffsetInputStream(CachingStreamBacking backing, ulong position)
        {
            _backing = backing;
            _backing.AddRef();
            _cursor.Seek(position);
        }

        public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
            IBuffer buffer,
            uint count,
            InputStreamOptions options)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _cursor.ReadAsync(_backing, buffer, count, options);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _backing.Release();
            }
        }
    }

    /// <summary>Per-instance read cursor: serialized reads plus a seek epoch.</summary>
    private sealed class StreamCursor
    {
        private readonly SemaphoreSlim _readGate = new(1, 1);
        private readonly Lock _positionLock = new();
        private ulong _position;
        private long _seekEpoch;

        public ulong Position
        {
            get
            {
                lock (_positionLock)
                {
                    return _position;
                }
            }
        }

        public void Seek(ulong position)
        {
            lock (_positionLock)
            {
                _position = position;
                _seekEpoch++;
            }
        }

        public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
            CachingStreamBacking backing,
            IBuffer buffer,
            uint count,
            InputStreamOptions options)
        {
            return AsyncInfo.Run<IBuffer, uint>(async (ct, progress) =>
            {
                await _readGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ulong start;
                    long epoch;
                    lock (_positionLock)
                    {
                        start = _position;
                        epoch = _seekEpoch;
                    }

                    var bytesRead = await backing
                        .ReadAtAsync(start, buffer, count, options, ct)
                        .ConfigureAwait(false);

                    lock (_positionLock)
                    {
                        // A Seek during the read wins; otherwise advance past what was read.
                        if (_seekEpoch == epoch)
                        {
                            _position = start + (ulong)bytesRead;
                        }
                    }

                    progress.Report((uint)bytesRead);
                    return buffer;
                }
                finally
                {
                    _readGate.Release();
                }
            });
        }
    }
}

internal sealed class CachingStreamBacking
{
    public const int ChunkSize = 256 * 1024; // 256 KiB aligned HTTP Range chunks

    private const string FilePrefix = "active_";
    private const string FileExtension = ".part";
    private static readonly TimeSpan RefreshCooldown = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FailedRefreshBackoff = TimeSpan.FromSeconds(2);

    private readonly HttpClient _httpClient;
    private readonly IStreamResolver _streamResolver;
    private readonly AudioQuality _quality;
    private readonly CodecPreference _codecPreference;
    private readonly StreamCacheRepository? _cache;
    private readonly ResolvedAudioStream _initialStream;
    private readonly SafeFileHandle _fileHandle;
    private readonly bool[] _chunkReady;
    private readonly ConcurrentDictionary<int, Task> _inFlightChunks = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    // Cancels every background download once the last stream reference is released.
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;

    private ResolvedAudioStream _current;
    private int _refCount = 1;
    private int _disposed;
    private int _cacheCommitStarted;

    // File I/O references: 1 for the backing itself plus one per in-flight RandomAccess call.
    // The handle is closed (and, via DeleteOnClose, the file deleted) only when this reaches 0,
    // so a read or write that is still running never sees a disposed handle.
    private int _ioRefs = 1;

    private DateTimeOffset _lastRefreshUtc;
    private DateTimeOffset _lastFailedRefreshUtc;

    public CachingStreamBacking(
        ResolvedAudioStream initialStream,
        HttpClient httpClient,
        IStreamResolver streamResolver,
        AudioQuality quality,
        CodecPreference codecPreference,
        StreamCacheRepository? cache)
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
        _initialStream = initialStream;
        _cache = cache;
        _httpClient = httpClient;
        _streamResolver = streamResolver;
        _quality = quality;
        _codecPreference = codecPreference;
        _disposeToken = _disposeCts.Token;

        var chunkCount = (int)((initialStream.ContentLength + ChunkSize - 1) / ChunkSize);
        _chunkReady = new bool[chunkCount];

        var streamsDir = GetStreamsDirectory();
        Directory.CreateDirectory(streamsDir);
        var tempFilePath = Path.Combine(
            streamsDir,
            $"{FilePrefix}{initialStream.VideoId}_{initialStream.Itag}_{Guid.NewGuid():N}{FileExtension}");

        // DeleteOnClose: the OS removes the file when the handle closes, including when the
        // process is killed, so partial downloads never accumulate. A complete one is copied to
        // the smart cache first (CommitToCacheIfComplete).
        _fileHandle = File.OpenHandle(
            tempFilePath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.Read | FileShare.Delete,
            FileOptions.Asynchronous | FileOptions.RandomAccess | FileOptions.DeleteOnClose,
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

    public static void SweepOrphanedFiles()
    {
        try
        {
            var dir = GetStreamsDirectory();
            if (!Directory.Exists(dir))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(dir, $"{FilePrefix}*{FileExtension}"))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // Still open somewhere; DeleteOnClose removes it when that handle closes.
                }
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static string GetStreamsDirectory()
    {
        return StreamCacheRepository.GetDefaultDirectory();
    }

    public void AddRef()
    {
        Interlocked.Increment(ref _refCount);
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _refCount) == 0 &&
            Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _disposeCts.Cancel(); } catch { }
            ReleaseIo();
        }
    }

    private bool TryAcquireIo()
    {
        while (true)
        {
            var current = Volatile.Read(ref _ioRefs);
            if (current <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _ioRefs, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private void ReleaseIo()
    {
        if (Interlocked.Decrement(ref _ioRefs) == 0)
        {
            try { _fileHandle.Dispose(); } catch { }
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

        // Media Foundation asks for large reads; pool them instead of allocating LOH arrays per call.
        var tempBuffer = ArrayPool<byte>.Shared.Rent(maxReadable);
        try
        {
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

                if (!TryAcquireIo())
                {
                    break;
                }

                int readNow;
                try
                {
                    readNow = await RandomAccess
                        .ReadAsync(_fileHandle, tempBuffer.AsMemory(totalRead, availableInChunk), currentOffset, cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    ReleaseIo();
                }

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
        finally
        {
            ArrayPool<byte>.Shared.Return(tempBuffer);
        }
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

    /// <inheritdoc cref="CachingRandomAccessStream.LastFetchError"/>
    public Exception? LastFetchError => Volatile.Read(ref _lastFetchError);

    private Exception? _lastFetchError;

    private async Task FetchAndStoreChunkAsync(int chunkIndex)
    {
        var disposeToken = _disposeToken;
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _chunkReady[chunkIndex]))
            {
                return;
            }

            var rangeStart = (long)chunkIndex * ChunkSize;
            var rangeEnd = Math.Min(rangeStart + ChunkSize - 1, _current.ContentLength - 1);
            var expectedLength = rangeEnd - rangeStart + 1;
            var coversWholeFile = rangeStart == 0 && rangeEnd == _current.ContentLength - 1;

            // Proactive URL refresh before 6h expiry.
            if (_current.IsNearExpiry(DateTimeOffset.UtcNow))
            {
                await RefreshStreamUrlAsync(disposeToken).ConfigureAwait(false);
            }

            // A network blip shouldn't end the track: range GETs are idempotent, so transient
            // failures are sent again a couple of times (RangeFetchRetryPolicy).
            for (var retry = 0; ; retry++)
            {
                try
                {
                    await FetchChunkOnceAsync(chunkIndex, rangeStart, rangeEnd, expectedLength, coversWholeFile, disposeToken).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (RangeFetchRetryPolicy.ShouldRetry(ex, retry, disposeToken))
                {
                    var delay = RangeFetchRetryPolicy.Delay(retry);
                    Boombox.Core.DiagLog.Write("Stream", $"Chunk {chunkIndex} retry {retry + 1}/{RangeFetchRetryPolicy.MaxRetries} in {delay.TotalMilliseconds:F0} ms after {ex.GetType().Name}: {ex.Message}");
                    await Task.Delay(delay, disposeToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (!disposeToken.IsCancellationRequested)
        {
            Volatile.Write(ref _lastFetchError, ex);
            Boombox.Core.DiagLog.Write("Stream", $"Chunk {chunkIndex} failed: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally
        {
            _inFlightChunks.TryRemove(chunkIndex, out _);
        }
    }

    /// <summary>
    /// One range GET of the chunk (plus a single retry with a refreshed URL on 403/410), written to
    /// the backing file. Throws on failure; the caller decides whether to try again.
    /// </summary>
    private async Task FetchChunkOnceAsync(
        int chunkIndex,
        long rangeStart,
        long rangeEnd,
        long expectedLength,
        bool coversWholeFile,
        CancellationToken disposeToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var current = _current;
            if (current.Source is not DirectHttpStreamSource httpSource)
            {
                throw new InvalidOperationException("Refreshed stream source is no longer DirectHttp.");
            }

            using var req = StreamRangeRequest.Create(httpSource, rangeStart, rangeEnd);
            using var res = await _httpClient
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, disposeToken)
                .ConfigureAwait(false);

            Boombox.Core.DiagLog.Write("Stream", $"Chunk {chunkIndex} attempt={attempt} HTTP {(int)res.StatusCode} ({res.StatusCode}) range={rangeStart}-{rangeEnd}");

            if (res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone && attempt == 0)
            {
                await RefreshStreamUrlAsync(disposeToken).ConfigureAwait(false);
                continue;
            }

            res.EnsureSuccessStatusCode();

            // A 200 means the server ignored Range and sent the file from byte 0; writing that at
            // rangeStart would corrupt the cache. Only accept it when the chunk is the whole file.
            if (res.StatusCode != HttpStatusCode.PartialContent && !coversWholeFile)
            {
                throw new HttpRequestException(
                    $"Expected 206 Partial Content for range {rangeStart}-{rangeEnd}, got {(int)res.StatusCode}.");
            }

            var data = await res.Content.ReadAsByteArrayAsync(disposeToken).ConfigureAwait(false);
            Boombox.Core.DiagLog.Write("Stream", $"Chunk {chunkIndex} downloaded {data.Length} bytes");

            // A short body (dropped connection) must not mark the chunk ready: the missing tail
            // would read back as zeros from the sparse file.
            if (data.Length != expectedLength)
            {
                throw new HttpRequestException(
                    $"Chunk {chunkIndex} returned {data.Length} bytes, expected {expectedLength}.");
            }

            if (Volatile.Read(ref _disposed) != 0 || !TryAcquireIo())
            {
                return;
            }

            try
            {
                await RandomAccess.WriteAsync(_fileHandle, data, rangeStart, disposeToken).ConfigureAwait(false);
            }
            finally
            {
                ReleaseIo();
            }

            Volatile.Write(ref _chunkReady[chunkIndex], true);
            CommitToCacheIfComplete();
            return;
        }
    }

    /// <summary>Blocks <see cref="CommitToCacheIfComplete"/> (a copy already running still finishes).</summary>
    public void DoNotCache() => Interlocked.Exchange(ref _cacheCommitStarted, 1);

    /// <summary>
    /// Once every chunk is on disk, copies the file to the smart cache. The I/O reference keeps the
    /// file open until the copy ends, even if the track is skipped meanwhile.
    /// </summary>
    private void CommitToCacheIfComplete()
    {
        if (_cache is null || _initialStream.Profile is null)
        {
            return;
        }

        for (var i = 0; i < _chunkReady.Length; i++)
        {
            if (!Volatile.Read(ref _chunkReady[i]))
            {
                return;
            }
        }

        if (Interlocked.Exchange(ref _cacheCommitStarted, 1) != 0 || !TryAcquireIo())
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _cache.CommitAsync(_initialStream, CopyToAsync).ConfigureAwait(false);
            }
            finally
            {
                ReleaseIo();
            }
        });
    }

    private async Task CopyToAsync(SafeFileHandle destination)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            long offset = 0;
            while (offset < _initialStream.ContentLength)
            {
                var count = (int)Math.Min(ChunkSize, _initialStream.ContentLength - offset);
                var read = await RandomAccess.ReadAsync(_fileHandle, buffer.AsMemory(0, count), offset).ConfigureAwait(false);
                if (read == 0)
                {
                    return; // Short copy: CommitAsync rejects it by length.
                }

                await RandomAccess.WriteAsync(destination, buffer.AsMemory(0, read), offset).ConfigureAwait(false);
                offset += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task RefreshStreamUrlAsync(CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (now - _lastRefreshUtc < RefreshCooldown || now - _lastFailedRefreshUtc < FailedRefreshBackoff)
            {
                return;
            }

            ResolvedAudioStream refreshed;
            try
            {
                refreshed = await _streamResolver.ResolveAsync(
                    _current.VideoId,
                    _quality,
                    _codecPreference,
                    exactItag: _current.Itag,
                    forceRefresh: true,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Only a short backoff after a failure: a transient error must not block the
                // next refresh for the full success cooldown.
                _lastFailedRefreshUtc = DateTimeOffset.UtcNow;
                throw;
            }

            if (refreshed.Itag != _current.Itag || refreshed.ContentLength != _current.ContentLength)
            {
                _lastFailedRefreshUtc = DateTimeOffset.UtcNow;
                throw new InvalidOperationException(
                    $"Stream topology changed during refresh (itag {_current.Itag}->{refreshed.Itag}, len {_current.ContentLength}->{refreshed.ContentLength}).");
            }

            _current = refreshed;
            _lastRefreshUtc = DateTimeOffset.UtcNow;
        }
        finally
        {
            _refreshGate.Release();
        }
    }
}
