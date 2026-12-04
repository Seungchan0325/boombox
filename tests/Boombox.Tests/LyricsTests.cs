using System.Text.Json;
using Boombox.Core;
using Boombox.Core.Models;
using Boombox.InnerTube.Lyrics;
using Boombox.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Boombox.Tests;

public sealed class LyricsTests
{
    [Fact]
    public void LrcParser_ExpandsMultiStampLines_SortsAndSkipsMetadata()
    {
        const string lrc = """
            [ar:Someone]
            [ti:Song]
            [00:12.34][01:20.50]chorus
            [00:05.1]intro
            [00:30.123] verse <00:31.00>with <00:31.50>words
            [00:40.00]
            not a lyric line
            """;

        var lines = LrcParser.Parse(lrc);

        Assert.Equal(
            [
                (TimeSpan.FromMilliseconds(5_100), "intro"),
                (TimeSpan.FromMilliseconds(12_340), "chorus"),
                (TimeSpan.FromMilliseconds(30_123), "verse with words"),
                (TimeSpan.FromMilliseconds(40_000), ""),
                (TimeSpan.FromMilliseconds(80_500), "chorus"),
            ],
            lines.Select(l => (l.Timestamp, l.Text)));
    }

    [Fact]
    public void LrcParser_AppliesOffsetTag_AndRoundTripsThroughToLrc()
    {
        var lines = LrcParser.Parse("[offset:+500]\n[00:01.00]a\n[00:00.20]b\n");
        Assert.Equal(TimeSpan.Zero, lines[0].Timestamp); // 0.2 s - 0.5 s clamps to zero
        Assert.Equal(TimeSpan.FromMilliseconds(500), lines[1].Timestamp);

        var reparsed = LrcParser.Parse(LrcParser.ToLrc(lines));
        Assert.Equal(lines, reparsed);

        Assert.Empty(LrcParser.Parse(null));
        Assert.Empty(LrcParser.Parse("plain text only"));
    }

    [Theory]
    [InlineData(0, -1)]
    [InlineData(999, -1)]
    [InlineData(1_000, 0)]
    [InlineData(4_999, 0)]
    [InlineData(5_000, 1)]
    [InlineData(600_000, 2)]
    public void LyricsTimeline_FindsLineBeingSung(int positionMs, int expected)
    {
        SyncedLyricLine[] lines =
        [
            new(TimeSpan.FromSeconds(1), "a"),
            new(TimeSpan.FromSeconds(5), "b"),
            new(TimeSpan.FromSeconds(9), "c"),
        ];

        Assert.Equal(expected, LyricsTimeline.FindActiveLineIndex(lines, TimeSpan.FromMilliseconds(positionMs)));
        Assert.Equal(-1, LyricsTimeline.FindActiveLineIndex([], TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void YtmLyricsParser_ReadsTimedLyricsModel()
    {
        const string json = """
            {
              "contents": {
                "elementRenderer": { "newElement": { "type": { "componentType": { "model": {
                  "timedLyricsModel": { "lyricsData": { "timedLyricsData": [
                    { "lyricLine": "second", "cueRange": { "startTimeMilliseconds": "4200", "endTimeMilliseconds": "6000" } },
                    { "lyricLine": "first", "cueRange": { "startTimeMilliseconds": 1500, "endTimeMilliseconds": "4200" } },
                    { "lyricLine": "broken", "cueRange": { } }
                  ] } }
                } } } } }
              }
            }
            """;

        var result = YtmLyricsParser.Parse(json);

        Assert.True(result.HasSynced);
        Assert.Equal(["first", "second"], result.SyncedLines.Select(l => l.Text));
        Assert.Equal(TimeSpan.FromMilliseconds(1500), result.SyncedLines[0].Timestamp);
    }

    [Fact]
    public void YtmLyricsParser_ReadsPlainShelfAndSourceFooter()
    {
        const string json = """
            {
              "contents": { "sectionListRenderer": { "contents": [ {
                "musicDescriptionShelfRenderer": {
                  "description": { "runs": [ { "text": "line one\r\nline two" } ] },
                  "footer": { "runs": [ { "text": "출처: Musixmatch" } ] }
                }
              } ] } }
            }
            """;

        var result = YtmLyricsParser.Parse(json);

        Assert.False(result.HasSynced);
        Assert.Equal("line one\nline two", result.PlainText);
        Assert.Equal("Musixmatch", result.Attribution);
        Assert.Equal(YtmLyricsResult.Empty, YtmLyricsParser.Parse("not json"));
    }

    [Theory]
    [InlineData("Source: Musixmatch", "Musixmatch")]
    [InlineData("출처: LyricFind", "LyricFind")]
    [InlineData("Musixmatch", "Musixmatch")]
    [InlineData("Lyrics licensed and provided by: Someone", "Lyrics licensed and provided by: Someone")]
    public void YtmLyricsParser_KeepsOnlyTheProviderName(string footer, string expected)
        => Assert.Equal(expected, YtmLyricsParser.ProviderName(footer));

    [Theory]
    [InlineData("Ditto (Official Audio)", "Ditto")]
    [InlineData("Hype Boy [Official MV]", "Hype Boy")]
    [InlineData("Gesture(제스쳐) (feat. Jeebanoff)", "Gesture(제스쳐)")]
    [InlineData("Song Name - Remastered 2011", "Song Name")]
    [InlineData("Track ft. Someone", "Track")]
    [InlineData("Love Dive - Single", "Love Dive")]
    [InlineData("(Official Audio)", "(Official Audio)")]
    public void LyricsMatching_CleansYouTubeTitleNoise(string title, string expected)
        => Assert.Equal(expected, LyricsMatching.CleanTitle(title));

    [Fact]
    public void LyricsMatching_PicksNearestSyncedCandidateWithinTolerance()
    {
        LrcLibRecord Rec(long id, double duration, string? synced, string? plain = null, bool instrumental = false)
            => new(id, "t", "a", null, duration, instrumental, plain, synced);

        var candidates = new[]
        {
            Rec(1, 200, synced: null, plain: "plain only"),
            Rec(2, 207, synced: "[00:01.00]too far\n[03:15.00]end"),
            Rec(3, 202.5, synced: "[00:01.00]ok\n[03:15.00]end"),
            Rec(4, 201, synced: "[00:01.00]closest\n[03:15.00]end"),
        };

        Assert.Equal(4, LyricsMatching.SelectSyncedCandidate(candidates, 200)!.Id);
        Assert.Null(LyricsMatching.SelectSyncedCandidate([candidates[0], candidates[1]], 200));
        Assert.Null(LyricsMatching.SelectSyncedCandidate(candidates, null)); // unknown length: no search match (review finding)
        Assert.Equal(1, LyricsMatching.SelectPlainCandidate(candidates, 200)!.Id);
    }

    [Fact]
    public void LrcLibRecord_DeserializesApiShape()
    {
        const string json = """
            [{"id":3396226,"trackName":"I Want to Live","artistName":"Borislav Slavov","albumName":"Baldur's Gate 3","duration":233.0,
              "instrumental":false,"plainLyrics":"I feel your breath","syncedLyrics":"[00:17.12] I feel your breath"}]
            """;

        var records = JsonSerializer.Deserialize(json, LyricsJsonContext.Default.ListLrcLibRecord)!;

        var record = Assert.Single(records);
        Assert.Equal("I Want to Live", record.TrackName);
        Assert.Equal(233.0, record.Duration);
        Assert.Single(LrcParser.Parse(record.SyncedLyrics));
    }

    [Fact]
    public void LyricsSource_TtlPolicy()
    {
        Assert.Equal(TimeSpan.FromDays(90), LyricsSource.GetTimeToLive(LyricsSource.LrcLibSynced));
        Assert.Equal(TimeSpan.FromDays(90), LyricsSource.GetTimeToLive(LyricsSource.Instrumental));
        Assert.Equal(TimeSpan.FromDays(14), LyricsSource.GetTimeToLive(LyricsSource.YtmPlain));
        Assert.Equal(TimeSpan.FromDays(7), LyricsSource.GetTimeToLive(LyricsSource.None));
    }

    [Fact]
    public void LyricsCacheRepository_StoresDocumentsNegativeEntriesAndExpiry()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"boombox_lyrics_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var db = new BoomboxDatabase(Path.Combine(tempDir, "boombox.db"));
            db.EnsureInitialized();
            var repo = new LyricsCacheRepository(db);
            var now = new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);

            repo.Save("v1", LyricsSource.LrcLibSynced, "[00:01.00]hello\n", "hello", "LRCLIB", now);
            var hit = repo.TryGet("v1")!;
            Assert.False(hit.IsExpired(now.AddDays(89)));
            Assert.True(hit.IsExpired(now.AddDays(90)));
            var doc = hit.ToDocument()!;
            Assert.True(doc.HasSyncedLyrics);
            Assert.Equal("hello", doc.SyncedLines[0].Text);

            repo.Save("v1", LyricsSource.Instrumental, null, null, "LRCLIB", now); // upsert
            Assert.True(repo.TryGet("v1")!.ToDocument()!.IsInstrumental);

            repo.Save("v2", LyricsSource.None, null, null, null, now);
            Assert.Null(repo.TryGet("v2")!.ToDocument());
            repo.Remove("v2");
            Assert.Null(repo.TryGet("v2"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("https://lh3.googleusercontent.com/abc=w120-h120-l90-rj", "https://lh3.googleusercontent.com/abc=w544-h544-l90-rj")]
    [InlineData("https://yt3.ggpht.com/xyz=s88-c-k", "https://yt3.ggpht.com/xyz=s544-c-k")]
    [InlineData("https://i.ytimg.com/vi/abc/hqdefault.jpg", "https://i.ytimg.com/vi/abc/hqdefault.jpg")]
    [InlineData(null, null)]
    public void ArtworkUrl_RequestsLargerGoogleImages(string? url, string? expected)
        => Assert.Equal(expected, ArtworkUrl.ForSize(url, 544));
}
