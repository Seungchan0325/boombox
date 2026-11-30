using System.Net;
using System.Reflection;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Playback;
using Boombox.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Boombox.Tests;

public sealed class OfflineTests : IDisposable
{
    private static readonly StreamProfile Profile = new(AudioQuality.High, CodecPreference.OpusFirst, true);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"boombox-offline-{Guid.NewGuid():N}");
    private readonly BoomboxDatabase _database;
    private readonly OfflineRepository _repository;
    private readonly StreamCacheRepository _cache;
    private readonly FakeNetwork _network = new();
    private readonly InnerTubeFake _innerTube;
    private readonly IInnerTubeClient _client;
    private readonly List<IDisposable> _disposables = [];
    private string? _account = "account-a";

    public OfflineTests()
    {
        _database = new BoomboxDatabase(Path.Combine(_root, "boombox.db"));
        _repository = new OfflineRepository(_database, Path.Combine(_root, "offline"));
        _cache = new StreamCacheRepository(_database, static () => long.MaxValue, Path.Combine(_root, "streams"));
        _client = DispatchProxy.Create<IInnerTubeClient, InnerTubeFake>();
        _innerTube = (InnerTubeFake)(object)_client;
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static Track MakeTrack(string id, bool available = true) =>
        new(id, $"Song {id}", [new ArtistRef("Artist", "UC1")], new AlbumRef("Album"), ThumbnailUrl: $"https://img/{id}")
        {
            IsAvailable = available
        };

    private static OfflineCollection MakeCollection(string id, string? account = "x") => new(id, $"List {id}", null, true, account);

    private static ResolvedAudioStream MakeStream(string id, int size = 100) =>
        new(id, 774, "audio/webm", size, new DirectHttpStreamSource(new Uri($"https://audio/{id}")),
            DateTimeOffset.UtcNow.AddHours(6), LoudnessDb: -2, BitrateBps: 256_000, Profile: Profile);

    private string WriteTemp(int size = 100)
    {
        Directory.CreateDirectory(_repository.AudioDirectory);
        var path = Path.Combine(_repository.AudioDirectory, $"{Guid.NewGuid():N}.part");
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    private void CompleteAll()
    {
        while (_repository.TakeNext() is { } job)
        {
            Assert.True(_repository.Complete(job.Track.VideoId, MakeStream(job.Track.VideoId), WriteTemp()));
        }
    }

    private string[] AudioFiles() =>
        Directory.Exists(_repository.AudioDirectory) ? Directory.GetFiles(_repository.AudioDirectory) : [];

    private static string PathOf(ResolvedAudioStream? stream) =>
        Assert.IsType<LocalFileStreamSource>(Assert.IsType<ResolvedAudioStream>(stream).Source).FilePath;

    private OfflineDownloader MakeDownloader() =>
        new(_network, _cache, new HttpClient(_network), static () => true, _repository.AudioDirectory);

    private OfflineSyncService MakeService()
    {
        var service = new OfflineSyncService(
            _repository,
            MakeDownloader(),
            _client,
            () => _account,
            static () => new AppSettings(EnableOfflinePlaylistAutoSync: false),
            retryDelay: TimeSpan.Zero,
            networkRetryDelay: TimeSpan.FromMilliseconds(50),
            startupSyncDelay: TimeSpan.Zero);
        _disposables.Add(service);
        return service;
    }

    private async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "Timed out: " + string.Join(", ", _repository.GetTracks().Select(static t => $"{t.Track.VideoId}={t.State} {t.LastError}")));
    }

    private OfflineTrackState StateOf(string id) => _repository.GetTracks().Single(t => t.Track.VideoId == id).State;

    // ── Repository ──────────────────────────────────────────────────────────────

    [Fact]
    public void Pin_Download_And_Reopen_KeepsTrackAndMetadata()
    {
        _repository.PinTrack(MakeTrack("a"));
        Assert.Null(_repository.TryGet("a", true));
        CompleteAll();

        var reopened = new OfflineRepository(new BoomboxDatabase(_database.DatabasePath), Path.Combine(_root, "offline"));
        reopened.Reconcile();
        var stream = reopened.TryGet("a", true);

        Assert.True(Assert.IsType<LocalFileStreamSource>(stream!.Source).IsOffline);
        Assert.Equal((774, "audio/webm", -2d, Profile), (stream.Itag, stream.MimeType, stream.LoudnessDb, stream.Profile));
        Assert.Null(reopened.TryGet("a", isOpusSupported: false));
        var track = Assert.Single(reopened.GetTracks());
        Assert.Equal(("Song a", "Artist", "Album"), (track.Track.Title, track.Track.ArtistsDisplay, track.Track.Album?.Title));
        Assert.Equal(100, reopened.GetTotalSizeBytes());
    }

    [Fact]
    public void Tracks_AreDeletedOnlyWhenNothingKeepsThem()
    {
        _repository.SaveCollection(MakeCollection("VL1"), [MakeTrack("shared"), MakeTrack("only1"), MakeTrack("pinned")]);
        _repository.SaveCollection(MakeCollection("VL2"), [MakeTrack("shared")]);
        _repository.PinTrack(MakeTrack("pinned"));
        CompleteAll();
        Assert.Equal(3, AudioFiles().Length);

        _repository.RemoveCollection("VL1");
        Assert.Equal(["pinned", "shared"], _repository.GetTracks().Select(static t => t.Track.VideoId).Order());
        Assert.Equal(2, AudioFiles().Length);

        _repository.UnpinTrack("shared"); // Still in VL2.
        Assert.NotNull(_repository.TryGet("shared", true));

        _repository.RemoveCollection("VL2");
        _repository.UnpinTrack("pinned");
        Assert.Empty(_repository.GetTracks());
        Assert.Empty(AudioFiles());
    }

    [Fact]
    public void Update_AddsRemovesAndReorders_ButNotForARemovedCollection()
    {
        _repository.SaveCollection(MakeCollection("VL1"), [MakeTrack("a"), MakeTrack("b")]);
        CompleteAll();

        Assert.True(_repository.UpdateCollection("VL1", "Renamed", null, [MakeTrack("c"), MakeTrack("b"), MakeTrack("c")]));
        Assert.Equal(["c", "b"], _repository.GetTracks("VL1").Select(static t => t.Track.VideoId));
        Assert.Equal(OfflineTrackState.Completed, StateOf("b"));
        Assert.Equal(OfflineTrackState.Queued, StateOf("c"));
        Assert.Single(AudioFiles());
        var collection = Assert.Single(_repository.GetCollections());
        Assert.Equal(("Renamed", 2, 1), (collection.Title, collection.TrackCount, collection.CompletedCount));

        _repository.RemoveCollection("VL1");
        Assert.False(_repository.UpdateCollection("VL1", "Back", null, [MakeTrack("a")]));
        Assert.Empty(_repository.GetTracks());
    }

    [Fact]
    public void UnavailableTrack_KeepsASavedFile_AndIsQueuedOnceAvailable()
    {
        _repository.SaveCollection(MakeCollection("VL1"), [MakeTrack("saved"), MakeTrack("gone", available: false)]);
        CompleteAll();
        Assert.Equal(OfflineTrackState.Unavailable, StateOf("gone"));

        _repository.UpdateCollection("VL1", "L", null, [MakeTrack("saved", available: false), MakeTrack("gone")]);
        Assert.NotNull(_repository.TryGet("saved", true));
        Assert.Equal(OfflineTrackState.Queued, StateOf("gone"));
    }

    [Fact]
    public void Redownload_KeepsTheOldFileUntilTheNewOneIsComplete()
    {
        _repository.PinTrack(MakeTrack("a"));
        CompleteAll();
        var oldPath = PathOf(_repository.TryGet("a", true));

        _repository.RequestRedownload("a");
        Assert.Null(_repository.TryGet("a", true));
        Assert.True(File.Exists(oldPath));

        CompleteAll();
        Assert.NotEqual(oldPath, PathOf(_repository.TryGet("a", true)));
        Assert.False(File.Exists(oldPath));
    }

    [Fact]
    public void TruncatedFile_IsDownloadedAgain()
    {
        _repository.PinTrack(MakeTrack("a"));
        CompleteAll();
        File.WriteAllBytes(PathOf(_repository.TryGet("a", true)), new byte[5]);

        Assert.Null(_repository.TryGet("a", true));
        Assert.Equal(OfflineTrackState.Queued, StateOf("a"));
    }

    [Fact]
    public void Complete_DiscardsATrackRemovedDuringItsDownload()
    {
        _repository.PinTrack(MakeTrack("a"));
        Assert.NotNull(_repository.TakeNext());
        _repository.UnpinTrack("a");

        Assert.False(_repository.Complete("a", MakeStream("a"), WriteTemp()));
        Assert.Null(_repository.TryGet("a", true));
    }

    [Fact]
    public void Reconcile_ResumesDownloads_RestoresMissingFiles_AndDeletesOrphans()
    {
        _repository.PinTrack(MakeTrack("missing"));
        _repository.PinTrack(MakeTrack("kept"));
        CompleteAll();
        File.Delete(PathOf(_repository.TryGet("missing", true)));
        _repository.PinTrack(MakeTrack("interrupted"));
        Assert.Equal("interrupted", _repository.TakeNext()!.Track.VideoId);
        var orphan = WriteTemp();

        _repository.Reconcile();

        Assert.Equal(OfflineTrackState.Queued, StateOf("missing"));
        Assert.Equal(OfflineTrackState.Queued, StateOf("interrupted"));
        Assert.NotNull(_repository.TryGet("kept", true));
        Assert.False(File.Exists(orphan));
    }

    [Fact]
    public async Task Resolver_PrefersOffline_AndReportsProblemsToTheRightStore()
    {
        await _cache.CommitAsync(MakeStream("a"), static async h => await RandomAccess.WriteAsync(h, new byte[100], 0));
        _repository.PinTrack(MakeTrack("a"));
        CompleteAll();
        var resolver = new ThreeTierStreamResolver(_network, _repository, _cache, static () => true);

        // An offline file plays at any streaming quality.
        var offline = await resolver.ResolveAsync("a", AudioQuality.Low, CodecPreference.OpusFirst);
        Assert.True(Assert.IsType<LocalFileStreamSource>(offline.Source).IsOffline);

        resolver.ReportUnusable(offline);
        var cached = await resolver.ResolveAsync("a", AudioQuality.High, CodecPreference.OpusFirst);
        Assert.False(Assert.IsType<LocalFileStreamSource>(cached.Source).IsOffline);
        Assert.True(File.Exists(PathOf(offline)));

        resolver.ReportUnusable(cached);
        Assert.IsType<DirectHttpStreamSource>((await resolver.ResolveAsync("a", AudioQuality.High, CodecPreference.OpusFirst)).Source);
    }

    // ── Downloads ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Downloader_WritesEveryChunk_AndContinuesAfterAnExpiredUrl()
    {
        _network.Size = (2 * 1024 * 1024) + 123;
        _network.ForbiddenRequest = 2;

        var (stream, path) = await MakeDownloader().DownloadAsync("a", AudioQuality.High, false, default);

        Assert.Equal(_network.Content("a"), await File.ReadAllBytesAsync(path));
        Assert.Equal(Profile, stream.Profile);
        Assert.Equal(2, _network.Resolves);
    }

    [Fact]
    public async Task Downloader_CopiesFromTheSmartCache_WithoutTheNetwork()
    {
        await _cache.CommitAsync(MakeStream("a"), static async h => await RandomAccess.WriteAsync(h, new byte[100], 0));

        var (_, path) = await MakeDownloader().DownloadAsync("a", AudioQuality.High, false, default);

        Assert.Equal(100, new FileInfo(path).Length);
        Assert.Equal((0, 0), (_network.Resolves, _network.Requests));
    }

    [Fact]
    public async Task Downloader_DeletesTheTempFileOnFailure()
    {
        _network.IgnoreRange = true;
        _network.Size = 2 * 1024 * 1024;

        await Assert.ThrowsAsync<InvalidOperationException>(() => MakeDownloader().DownloadAsync("a", AudioQuality.High, false, default));
        Assert.Empty(AudioFiles());
    }

    [Fact]
    public async Task Service_DownloadsAtMostTwoAtATime()
    {
        _network.Delay = TimeSpan.FromMilliseconds(20);
        _repository.SaveCollection(MakeCollection("VL1"), Enumerable.Range(0, 8).Select(static i => MakeTrack($"t{i}")).ToList());
        MakeService().Start();

        await WaitForAsync(() => _repository.GetTracks().All(static t => t.State == OfflineTrackState.Completed));
        Assert.Equal(2, _network.MaxConcurrent);

        // Work queued after the workers went idle is picked up too.
        _repository.PinTrack(MakeTrack("late"));
        await WaitForAsync(() => StateOf("late") == OfflineTrackState.Completed);
    }

    [Fact]
    public async Task Service_GivesUpAfterThreeAttempts_WithoutBlockingOthers_AndCanRetry()
    {
        _network.Unplayable = "bad";
        _repository.PinTrack(MakeTrack("bad"));
        _repository.PinTrack(MakeTrack("good"));
        MakeService().Start();

        await WaitForAsync(() => StateOf("bad") == OfflineTrackState.Failed && StateOf("good") == OfflineTrackState.Completed);
        Assert.Equal(3, _network.UnplayableResolves);

        _network.Unplayable = null;
        _repository.RetryFailed();
        await WaitForAsync(() => StateOf("bad") == OfflineTrackState.Completed);
    }

    [Fact]
    public async Task Service_WaitsForTheNetwork_WithoutUsingUpAttempts()
    {
        _network.Offline = true;
        _repository.PinTrack(MakeTrack("a"));
        MakeService().Start();

        await WaitForAsync(() => _network.OfflineCalls > OfflineSyncService.MaxAttempts);
        Assert.NotEqual(OfflineTrackState.Failed, StateOf("a"));

        _network.Offline = false;
        await WaitForAsync(() => StateOf("a") == OfflineTrackState.Completed);
    }

    [Fact]
    public async Task Service_StopRequeues_AndStartResumes()
    {
        _network.Delay = TimeSpan.FromMinutes(1);
        _repository.PinTrack(MakeTrack("a"));
        var service = MakeService();
        service.Start();
        await WaitForAsync(() => _network.Requests > 0);

        service.Stop();
        await WaitForAsync(() => StateOf("a") == OfflineTrackState.Queued);
        Assert.Empty(AudioFiles());

        _network.Delay = TimeSpan.Zero;
        service.Start();
        await WaitForAsync(() => StateOf("a") == OfflineTrackState.Completed);
    }

    // ── Sync ────────────────────────────────────────────────────────────────────

    private async Task<OfflineSyncService> SaveLikedSongsAsync(params string[] ids)
    {
        var service = MakeService();
        _innerTube.Pages = [(ids, null)];
        await service.SaveCollectionAsync(await service.LoadCollectionAsync("LM"));
        CompleteAll();
        return service;
    }

    [Fact]
    public async Task Sync_ReadsEveryPage_AndAppliesChanges()
    {
        var service = await SaveLikedSongsAsync("a", "b");
        Assert.Equal("VLLM", Assert.Single(_repository.GetCollections()).BrowseId);

        _innerTube.Pages = [(["c"], "page1"), (["b"], null)];
        Assert.Equal(new OfflineSyncResult(1, 0, 0), await service.SyncOfflinePlaylistsAsync());
        Assert.Equal(["c", "b"], _repository.GetTracks("VLLM").Select(static t => t.Track.VideoId));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("emptyPage")]
    [InlineData("repeatedToken")]
    [InlineData("error")]
    public async Task Sync_KeepsEverything_WhenTheListMayBeIncomplete(string problem)
    {
        var service = await SaveLikedSongsAsync("a", "b");
        _innerTube.Pages = problem switch
        {
            "empty" => [([], null)],
            "emptyPage" => [(["a"], "page1"), ([], null)],
            "repeatedToken" => [(["a"], "page1"), (["a"], "page1")],
            _ => [(["a"], "page9")] // Requesting a page that doesn't exist throws.
        };

        Assert.Equal(new OfflineSyncResult(0, 0, 1), await service.SyncOfflinePlaylistsAsync());
        Assert.Equal(2, _repository.GetTracks("VLLM").Count);
        Assert.Equal(2, AudioFiles().Length);
    }

    [Theory]
    [InlineData("account-b")]
    [InlineData(null)]
    public async Task Sync_SkipsCollectionsOfAnotherOrUnknownAccount(string? account)
    {
        var service = await SaveLikedSongsAsync("a", "b");
        _account = account;
        _innerTube.Pages = [(["other"], null)];

        Assert.Equal(new OfflineSyncResult(0, 1, 0), await service.SyncOfflinePlaylistsAsync());
        Assert.Equal(["a", "b"], _repository.GetTracks("VLLM").Select(static t => t.Track.VideoId));
        Assert.DoesNotContain("account-a", Assert.Single(_repository.GetCollections()).AccountKey);
    }

    [Fact]
    public async Task Sync_DiscardsAListLoadedWhileTheAccountChanged()
    {
        var service = await SaveLikedSongsAsync("a", "b");
        _innerTube.Pages = [(["other"], null)];
        _innerTube.OnRequest = () => _account = "account-b";

        Assert.Equal(new OfflineSyncResult(0, 0, 1), await service.SyncOfflinePlaylistsAsync());
        Assert.Equal(2, _repository.GetTracks("VLLM").Count);
    }

    // ── Fakes ───────────────────────────────────────────────────────────────────

    /// <summary>Resolver and audio server in one.</summary>
    private sealed class FakeNetwork : HttpMessageHandler, IStreamResolver
    {
        private readonly Lock _gate = new();
        private int _concurrent;
        private int _requests;
        private int _resolves;
        private int _offlineCalls;
        private int _unplayableResolves;

        public int Size { get; set; } = 100;
        public bool IgnoreRange { get; set; }
        public int ForbiddenRequest { get; set; }
        public string? Unplayable { get; set; }
        public volatile bool Offline;
        public TimeSpan Delay { get; set; }
        public int MaxConcurrent { get; private set; }
        public int Requests => Volatile.Read(ref _requests);
        public int Resolves => Volatile.Read(ref _resolves);
        public int OfflineCalls => Volatile.Read(ref _offlineCalls);
        public int UnplayableResolves => Volatile.Read(ref _unplayableResolves);

        public byte[] Content(string id)
        {
            var data = new byte[Size];
            new Random(id.Length).NextBytes(data);
            return data;
        }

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
                Interlocked.Increment(ref _offlineCalls);
                throw new HttpRequestException("offline");
            }

            if (videoId == Unplayable)
            {
                Interlocked.Increment(ref _unplayableResolves);
                throw new InvalidOperationException("UNPLAYABLE");
            }

            Interlocked.Increment(ref _resolves);
            return Task.FromResult(MakeStream(videoId, Size) with { Profile = null });
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var number = Interlocked.Increment(ref _requests);
            lock (_gate)
            {
                MaxConcurrent = Math.Max(MaxConcurrent, ++_concurrent);
            }

            try
            {
                await Task.Delay(Delay, cancellationToken);
                if (number == ForbiddenRequest)
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                var range = request.Headers.Range!.Ranges.Single();
                var data = Content(request.RequestUri!.Segments[^1]);
                return IgnoreRange
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }
                    : new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(data[(int)range.From!..((int)range.To! + 1)])
                    };
            }
            finally
            {
                lock (_gate)
                {
                    _concurrent--;
                }
            }
        }
    }

    /// <summary>Serves <see cref="Pages"/>; the continuation "pageN" is page N.</summary>
    public class InnerTubeFake : DispatchProxy
    {
        public (string[] Ids, string? Next)[] Pages { get; set; } = [];
        public Action? OnRequest { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IInnerTubeClient.GetCollectionDetailAsync))
            {
                throw new NotSupportedException(targetMethod?.Name);
            }

            OnRequest?.Invoke();
            var index = args![1] is string continuation ? int.Parse(continuation["page".Length..]) : 0;
            if (index >= Pages.Length)
            {
                return Task.FromException<CollectionDetail>(new HttpRequestException("page failed"));
            }

            var (ids, next) = Pages[index];
            var browseId = (string)args[0]!;
            return Task.FromResult(new CollectionDetail(
                browseId, browseId[2..], "Liked", null, null, null, null, null, null,
                IsAlbum: false, IsOwned: false, IsLikedSongs: true,
                ids.Select(static id => MakeTrack(id)).ToList(), next));
        }
    }
}
