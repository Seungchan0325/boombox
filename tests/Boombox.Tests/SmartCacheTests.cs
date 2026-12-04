using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.InnerTube.Streaming;
using Boombox.Playback;
using Boombox.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Boombox.Tests;

public sealed class SmartCacheTests : IDisposable
{
    private static readonly StreamProfile High = new(AudioQuality.High, CodecPreference.OpusFirst, true);
    private static readonly StreamProfile Normal = High with { Quality = AudioQuality.Normal };

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"boombox-cache-{Guid.NewGuid():N}");
    private readonly string _streams;
    private readonly BoomboxDatabase _database;
    private readonly StreamCacheRepository _cache;
    private long _maxBytes = 1000;

    public SmartCacheTests()
    {
        _streams = Path.Combine(_root, "streams");
        _database = new BoomboxDatabase(Path.Combine(_root, "boombox.db"));
        _cache = new StreamCacheRepository(_database, () => _maxBytes, _streams);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static ResolvedAudioStream MakeStream(string id, int size = 100, int itag = 774, StreamProfile? profile = null) =>
        new(id, itag, itag is 141 or 140 ? "audio/mp4" : "audio/webm", size,
            new DirectHttpStreamSource(new Uri("https://example.com/audio")),
            DateTimeOffset.UtcNow.AddHours(6),
            LoudnessDb: -3.5,
            BitrateBps: 256_000,
            TrackingUrls: new PlaybackTrackingUrls("https://example.com/playback", null),
            Profile: profile ?? High);

    private Task<bool> StoreAsync(ResolvedAudioStream stream, int? writtenBytes = null) =>
        _cache.CommitAsync(stream, async handle =>
            await RandomAccess.WriteAsync(handle, new byte[writtenBytes ?? (int)stream.ContentLength], 0));

    private static string PathOf(ResolvedAudioStream? stream) =>
        Assert.IsType<LocalFileStreamSource>(Assert.IsType<ResolvedAudioStream>(stream).Source).FilePath;

    [Fact]
    public async Task Commit_IsReusedWithItsMetadata_AfterRestart()
    {
        Assert.True(await StoreAsync(MakeStream("a")));

        var reopened = new StreamCacheRepository(new BoomboxDatabase(_database.DatabasePath), () => _maxBytes, _streams);
        reopened.Reconcile();
        var hit = reopened.TryGet("a", High);

        Assert.EndsWith("a_774.webm", PathOf(hit));
        Assert.Equal("audio/webm", hit!.MimeType);
        Assert.Equal(-3.5, hit.LoudnessDb);
        Assert.Equal(256_000, hit.BitrateBps);
        Assert.False(hit.IsNearExpiry(DateTimeOffset.UtcNow));
        Assert.Equal(100, await reopened.GetTotalSizeBytesAsync());
    }

    [Fact]
    public async Task Lookup_OnlyMatchesTheProfileItWasResolvedFor()
    {
        await StoreAsync(MakeStream("a", itag: 251, profile: Normal));

        Assert.Null(_cache.TryGet("a", High));
        Assert.NotNull(_cache.TryGet("a", Normal));
        Assert.Null(_cache.TryGet("a", Normal with { IsOpusSupported = false }));
    }

    [Fact]
    public async Task Commit_RejectsIncompleteOversizedAndUnsafeStreams()
    {
        Assert.False(await StoreAsync(MakeStream("short"), writtenBytes: 99));
        Assert.False(await StoreAsync(MakeStream("large", size: 1001)));
        Assert.False(await StoreAsync(MakeStream("..\\evil")));
        Assert.False(await StoreAsync(MakeStream("noprofile") with { Profile = null }));

        Assert.Null(_cache.TryGet("short", High));
        Assert.Empty(Directory.GetFiles(_streams));
    }

    [Fact]
    public async Task Eviction_RemovesLeastRecentlyPlayed_DownTo85Percent()
    {
        foreach (var id in new[] { "a", "b", "c", "d" })
        {
            await StoreAsync(MakeStream(id, size: 250));
        }

        Assert.NotNull(_cache.TryGet("a", High)); // "b" is now the oldest.
        await StoreAsync(MakeStream("e", size: 250));

        // 1250 > 1000, and the target is 850: two entries have to go.
        Assert.Null(_cache.TryGet("b", High));
        Assert.Null(_cache.TryGet("c", High));
        Assert.NotNull(_cache.TryGet("a", High));
        Assert.NotNull(_cache.TryGet("d", High));
        Assert.NotNull(_cache.TryGet("e", High));
        Assert.Equal(3, Directory.GetFiles(_streams).Length);
    }

    [Fact]
    public async Task TrimAndClear_KeepTracksInUse()
    {
        _cache.IsInUse = static id => id == "playing";
        await StoreAsync(MakeStream("playing", size: 300));
        await StoreAsync(MakeStream("other", size: 300));

        _maxBytes = 400;
        await _cache.TrimAsync();
        Assert.NotNull(_cache.TryGet("playing", High));
        Assert.Null(_cache.TryGet("other", High));

        await _cache.ClearSmartCacheAsync();
        Assert.NotNull(_cache.TryGet("playing", High));

        _cache.IsInUse = null;
        await _cache.ClearSmartCacheAsync();
        Assert.Equal(0, await _cache.GetTotalSizeBytesAsync());
        Assert.Empty(Directory.GetFiles(_streams));
    }

    [Fact]
    public async Task Lookup_DropsMissingAndTruncatedFiles()
    {
        await StoreAsync(MakeStream("missing"));
        await StoreAsync(MakeStream("truncated"));
        File.Delete(PathOf(_cache.TryGet("missing", High)));
        File.WriteAllBytes(PathOf(_cache.TryGet("truncated", High)), new byte[10]);

        Assert.Null(_cache.TryGet("missing", High));
        Assert.Null(_cache.TryGet("truncated", High));
        Assert.Equal(0, await _cache.GetTotalSizeBytesAsync());
    }

    [Fact]
    public async Task Invalidate_WhileFileIsOpen_IsNotReused_UntilDownloadedAgain()
    {
        await StoreAsync(MakeStream("a"));
        var path = PathOf(_cache.TryGet("a", High));
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            _cache.Invalidate("a", 774);
            Assert.Null(_cache.TryGet("a", High));
        }

        Assert.True(await StoreAsync(MakeStream("a")));
        Assert.NotNull(_cache.TryGet("a", High));
    }

    [Fact]
    public async Task Invalidate_DuringCommitCopy_WinsOverTheCommit()
    {
        // AAC (itag 141) fails to play the moment the download completes, while the copy into the
        // cache is still running: the unplayable file must not be stored after all.
        var stream = MakeStream("aac", itag: 141);

        var stored = await _cache.CommitAsync(stream, async handle =>
        {
            await RandomAccess.WriteAsync(handle, new byte[stream.ContentLength], 0);
            _cache.Invalidate("aac", 141);
        });

        Assert.False(stored);
        Assert.Null(_cache.TryGet("aac", High));

        // A later, separate download may store it again (same as after Invalidate on its own).
        Assert.True(await StoreAsync(stream));
    }

    [Fact]
    public async Task Reconcile_RemovesOrphanFiles_ButNotOpenDownloads()
    {
        await StoreAsync(MakeStream("a"));
        var orphan = Path.Combine(_streams, "orphan_774.webm");
        var part = Path.Combine(_streams, "active_x.part");
        File.WriteAllText(orphan, "x");
        File.WriteAllText(part, "x");

        _cache.Reconcile();

        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(part));
        Assert.NotNull(_cache.TryGet("a", High));
    }

    [Fact]
    public void Migration_UpgradesAVersion1Database()
    {
        var path = Path.Combine(_root, "v1.db");
        using (var conn = new SqliteConnection($"Data Source={path}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_utc TEXT NOT NULL);
                INSERT INTO schema_migrations VALUES (1, '2026-01-01');
                CREATE TABLE stream_cache (video_id TEXT, itag INTEGER, file_path TEXT NOT NULL,
                    size_bytes INTEGER, is_complete INTEGER, last_accessed_utc TEXT);
                CREATE INDEX idx_stream_cache_lru ON stream_cache (is_complete, last_accessed_utc);
                CREATE TABLE lyrics_cache (video_id TEXT PRIMARY KEY);
                INSERT INTO lyrics_cache VALUES ('keep');
                """;
            cmd.ExecuteNonQuery();
        }

        using var upgraded = new BoomboxDatabase(path).OpenConnection();
        using var check = upgraded.CreateCommand();
        check.CommandText = """
            SELECT (SELECT MAX(version) FROM schema_migrations)
                || '|' || (SELECT COUNT(*) FROM stream_cache WHERE profile = '')
                || '|' || (SELECT video_id FROM lyrics_cache);
            """;
        Assert.Equal($"{BoomboxDatabase.CurrentSchemaVersion}|0|keep", check.ExecuteScalar());
    }

    [Fact]
    public async Task Resolver_UsesCacheOffline_ButRefreshesFromNetwork()
    {
        var network = new FakeResolver { Result = MakeStream("a") with { Profile = null } };
        var resolver = new ThreeTierStreamResolver(network, new OfflineRepository(_database, _root), _cache, static () => true);

        var first = await resolver.ResolveAsync("a", AudioQuality.High, CodecPreference.OpusFirst);
        Assert.Equal(High, first.Profile);
        await StoreAsync(first);

        network.Offline = true;
        var replay = await resolver.ResolveAsync("a", AudioQuality.High, CodecPreference.OpusFirst);
        Assert.IsType<LocalFileStreamSource>(replay.Source);
        Assert.Equal(1, network.Calls);
        Assert.Null(await resolver.RevalidateAsync(replay)); // No network: no tracking URLs, no exception.

        network.Offline = false;
        var forced = await resolver.ResolveAsync("a", AudioQuality.High, CodecPreference.OpusFirst, forceRefresh: true);
        var exact = await resolver.ResolveAsync("a", AudioQuality.High, CodecPreference.OpusFirst, exactItag: 774);
        Assert.IsType<DirectHttpStreamSource>(forced.Source);
        Assert.IsType<DirectHttpStreamSource>(exact.Source);
    }

    [Fact]
    public async Task Revalidate_ReturnsTrackingUrls_AndSupersedesOnlyLowerQuality()
    {
        await StoreAsync(MakeStream("a", itag: 251));
        var network = new FakeResolver { Result = MakeStream("a", itag: 251) };
        var resolver = new ThreeTierStreamResolver(network, new OfflineRepository(_database, _root), _cache, static () => true);
        var cached = _cache.TryGet("a", High)!;

        Assert.NotNull(await resolver.RevalidateAsync(cached));
        Assert.NotNull(_cache.TryGet("a", High)); // Same format: keep it.

        network.Result = MakeStream("a", itag: 140);
        await resolver.RevalidateAsync(cached);
        Assert.NotNull(_cache.TryGet("a", High)); // A worse format: keep it.

        network.Result = MakeStream("a", itag: 774);
        await resolver.RevalidateAsync(cached);
        Assert.Null(_cache.TryGet("a", High)); // Better: stream it next time,
        Assert.True(File.Exists(PathOf(cached))); // but the playing file stays.
    }

    [Fact]
    public void FormatPriority_RanksUnlistedItagsLast()
    {
        Assert.True(AudioFormatPriority.IsBetter(High, 774, 251));
        Assert.False(AudioFormatPriority.IsBetter(High, 251, 774));
        Assert.False(AudioFormatPriority.IsBetter(High, 774, 774));
        Assert.True(AudioFormatPriority.IsBetter(High, 139, 999));
        Assert.False(AudioFormatPriority.IsBetter(High, 999, 139));
    }

    private sealed class FakeResolver : IStreamResolver
    {
        public required ResolvedAudioStream Result { get; set; }
        public bool Offline { get; set; }
        public int Calls { get; private set; }

        public Task<ResolvedAudioStream> ResolveAsync(
            string videoId,
            AudioQuality quality,
            CodecPreference codecPreference,
            int? exactItag = null,
            bool forceRefresh = false,
            CancellationToken cancellationToken = default)
        {
            if (Offline)
            {
                throw new HttpRequestException("offline");
            }

            Calls++;
            return Task.FromResult(Result);
        }
    }
}
