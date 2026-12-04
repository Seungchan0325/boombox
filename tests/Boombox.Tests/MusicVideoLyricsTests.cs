using System.Text.Json;
using Boombox.Core.Models;
using Boombox.InnerTube.Lyrics;
using Boombox.InnerTube.Parsers;
using Boombox.Storage;
using Xunit;

namespace Boombox.Tests;

/// <summary>
/// Lyrics on music videos (aespa "Supernova" MV HEiiTiLCymg, 3:17 with an intro) must not show
/// synced lines timed for the 2:59 album audio; the video type comes with the track.
/// </summary>
public sealed class MusicVideoLyricsTests
{
    private const string OmvConfig = """
        "watchEndpointMusicSupportedConfigs": { "watchEndpointMusicConfig": { "musicVideoType": "MUSIC_VIDEO_TYPE_OMV" } }
        """;

    private static readonly TimeSpan Hedge = TimeSpan.FromMilliseconds(50);

    // --- Video type on Track -------------------------------------------------------------------

    [Fact]
    public void ResponsiveRow_CarriesMusicVideoTypeFromPlayButton()
    {
        using var doc = JsonDocument.Parse($$"""
        {
          "flexColumns": [ { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Supernova" } ] } } } ],
          "overlay": { "musicItemThumbnailOverlayRenderer": { "content": { "musicPlayButtonRenderer": {
            "playNavigationEndpoint": { "watchEndpoint": { "videoId": "HEiiTiLCymg", {{OmvConfig}} } } } } } }
        }
        """);

        var track = RendererParsers.ParseResponsiveTrack(doc.RootElement)!;

        Assert.Equal(MusicVideoTypes.Omv, track.MusicVideoType);
    }

    [Fact]
    public void ResponsiveRow_FallsBackToTitleLink_AndUnknownStaysNull()
    {
        using var withTitleLink = JsonDocument.Parse("""
        {
          "playlistItemData": { "videoId": "G8YNFjruzPk" },
          "flexColumns": [ { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Supernova",
            "navigationEndpoint": { "watchEndpoint": { "videoId": "G8YNFjruzPk",
              "watchEndpointMusicSupportedConfigs": { "watchEndpointMusicConfig": { "musicVideoType": "MUSIC_VIDEO_TYPE_ATV" } } } } } ] } } } ]
        }
        """);
        using var bare = JsonDocument.Parse("""
        {
          "playlistItemData": { "videoId": "x" },
          "flexColumns": [ { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Song" } ] } } } ]
        }
        """);

        Assert.Equal(MusicVideoTypes.Atv, RendererParsers.ParseResponsiveTrack(withTitleLink.RootElement)!.MusicVideoType);
        Assert.Null(RendererParsers.ParseResponsiveTrack(bare.RootElement)!.MusicVideoType);
    }

    [Fact]
    public void QueueRow_AndCard_AndTopResult_CarryMusicVideoType()
    {
        var next = QueueParser.ParseWatchNext($$"""
        { "contents": { "singleColumnMusicWatchNextResultsRenderer": { "tabbedRenderer": { "watchNextTabbedResultsRenderer": { "tabs": [
          { "tabRenderer": { "content": { "musicQueueRenderer": { "content": { "playlistPanelRenderer": { "contents": [
            { "playlistPanelVideoRenderer": { "videoId": "HEiiTiLCymg", "title": { "runs": [ { "text": "Supernova" } ] },
              "navigationEndpoint": { "watchEndpoint": { "videoId": "HEiiTiLCymg", {{OmvConfig}} } } } }
          ] } } } } } }
        ] } } } } }
        """);

        using var card = JsonDocument.Parse($$"""
        {
          "title": { "runs": [ { "text": "Supernova" } ] },
          "navigationEndpoint": { "watchEndpoint": { "videoId": "HEiiTiLCymg", {{OmvConfig}} } }
        }
        """);

        var page = BrowseFeedParser.Parse($$"""
        { "contents": { "tabbedSearchResultsRenderer": { "tabs": [ { "tabRenderer": { "content": { "sectionListRenderer": { "contents": [
          { "musicCardShelfRenderer": {
            "title": { "runs": [ { "text": "Supernova" } ] },
            "onTap": { "watchEndpoint": { "videoId": "HEiiTiLCymg", {{OmvConfig}} } } } }
        ] } } } } ] } } }
        """);

        Assert.Equal(MusicVideoTypes.Omv, Assert.Single(next.Tracks).MusicVideoType);
        Assert.Equal(MusicVideoTypes.Omv, MusicVideoTypes.FindIn(next.Tracks, "HEiiTiLCymg"));
        Assert.Equal(MusicVideoTypes.Omv, RendererParsers.ParseTwoRowItem(card.RootElement)!.Track!.MusicVideoType);
        Assert.Equal(MusicVideoTypes.Omv, page.Sections.SelectMany(s => s.Items).Single(i => i.Track is not null).Track!.MusicVideoType);
    }

    [Fact]
    public void MusicVideoType_SurvivesQueueAndOfflineJson()
    {
        var track = new Track("HEiiTiLCymg", "Supernova", [new ArtistRef("aespa")]) { MusicVideoType = MusicVideoTypes.Omv };

        var json = JsonSerializer.Serialize(new[] { track }, StorageJsonContext.Default.TrackArray);
        var restored = Assert.Single(JsonSerializer.Deserialize(json, StorageJsonContext.Default.TrackArray)!);

        Assert.Equal(MusicVideoTypes.Omv, restored.MusicVideoType);
        // Queues saved before the field existed restore with an unknown type.
        Assert.Null(JsonSerializer.Deserialize("""{"VideoId":"a","Title":"t","Artists":[]}""", StorageJsonContext.Default.Track)!.MusicVideoType);
    }

    [Theory]
    [InlineData("MUSIC_VIDEO_TYPE_ATV", false)]
    [InlineData("MUSIC_VIDEO_TYPE_PRIVATELY_OWNED_TRACK", false)]
    [InlineData(null, false)]
    [InlineData("MUSIC_VIDEO_TYPE_OMV", true)]
    [InlineData("MUSIC_VIDEO_TYPE_UGC", true)]
    [InlineData("MUSIC_VIDEO_TYPE_PODCAST_EPISODE", true)]
    public void IsNotSongAudio(string? type, bool expected)
        => Assert.Equal(expected, MusicVideoTypes.IsNotSongAudio(type));

    // --- Pipeline: no synced lyrics for videos ------------------------------------------------

    [Fact]
    public async Task Video_YtmSyncedIsShownAsPlainText()
    {
        var ytm = new YtmLyricsResult([new SyncedLyricLine(TimeSpan.FromSeconds(1), "line a"), new SyncedLyricLine(TimeSpan.FromSeconds(3), "line b")], null, "LyricFind");
        var lrcCalls = 0;

        var choice = await LyricsPipeline.RunAsync(
            _ => Task.FromResult(ytm),
            _ => { lrcCalls++; return Task.FromResult(LrcLibOutcome.Empty); },
            Hedge,
            syncedAllowed: false);

        Assert.Equal(LyricsSource.YtmPlain, choice.Source);
        Assert.Null(choice.SyncedLrc);
        Assert.Equal("line a\nline b", choice.PlainText);
        Assert.Equal("LyricFind", choice.Attribution);
        Assert.Equal(0, lrcCalls);
    }

    [Fact]
    public async Task Video_LrcLibSyncedMatchGivesOnlyItsPlainText()
    {
        var synced = new LrcLibRecord(30165243, "Supernova", "aespa", "Armageddon", 199, false, "plain supernova", "[00:10.00]a\n[02:50.00]b");

        var choice = await LyricsPipeline.RunAsync(
            _ => Task.FromResult(YtmLyricsResult.Empty),
            _ => Task.FromResult(new LrcLibOutcome(synced, null, false)),
            Hedge,
            syncedAllowed: false);

        Assert.Equal(LyricsSource.LrcLibPlain, choice.Source);
        Assert.Null(choice.SyncedLrc);
        Assert.Equal("plain supernova", choice.PlainText);
    }

    [Fact]
    public async Task Song_StillGetsSynced()
    {
        var synced = new LrcLibRecord(1, "Supernova", "aespa", "Armageddon", 179, false, "plain", "[00:10.00]a\n[02:50.00]b");

        var choice = await LyricsPipeline.RunAsync(
            _ => Task.FromResult(YtmLyricsResult.Empty),
            _ => Task.FromResult(new LrcLibOutcome(synced, null, false)),
            Hedge);

        Assert.Equal(LyricsSource.LrcLibSynced, choice.Source);
    }

    [Theory]
    [InlineData(LyricsSource.LrcLibSynced, true, true)]
    [InlineData(LyricsSource.YtmSynced, true, true)]
    [InlineData(LyricsSource.YtmPlain, true, false)]
    [InlineData(LyricsSource.None, true, false)]
    [InlineData(LyricsSource.LrcLibSynced, false, false)]
    public void CachedSyncedEntryForVideoIsLookedUpAgain(string source, bool isNotSongAudio, bool expected)
        => Assert.Equal(expected, LyricsSource.NeedsRecheck(source, isNotSongAudio));

    // --- LRCLIB candidate sanity --------------------------------------------------------------

    [Fact]
    public void SyncedCandidate_RejectsTimingThatDoesNotFitItsDuration()
    {
        // Claims 200 s but its lines end at 1:30 (copied from a shorter edit).
        var endsEarly = new LrcLibRecord(1, "t", "a", null, 200, false, "p", "[00:05.00]a\n[01:30.00]b");
        // Lines run past the claimed length.
        var endsLate = new LrcLibRecord(2, "t", "a", null, 200, false, "p", "[00:05.00]a\n[03:30.00]b");
        var fine = new LrcLibRecord(3, "t", "a", null, 200, false, "p", "[00:05.00]a\n[03:05.00]b");

        Assert.False(LyricsMatching.HasPlausibleTiming(endsEarly, 200));
        Assert.False(LyricsMatching.HasPlausibleTiming(endsLate, 200));
        Assert.True(LyricsMatching.HasPlausibleTiming(fine, 200));
        Assert.Equal(3, LyricsMatching.SelectSyncedCandidate([endsEarly, endsLate, fine], 200)!.Id);
        Assert.Null(LyricsMatching.SelectSyncedCandidate([endsEarly, endsLate], 200));
    }

    [Fact]
    public void SyncedCandidate_NotAcceptedWithoutTrackDuration()
    {
        var synced = new LrcLibRecord(1, "t", "a", null, 200, false, "p", "[00:05.00]a\n[03:05.00]b");

        Assert.Null(LyricsMatching.SelectSyncedCandidate([synced], null));
        Assert.Null(LyricsMatching.SelectSyncedCandidate([synced], 0));
    }

    [Fact]
    public void VideoPlainCandidate_PrefersTheLongestEntryThatFitsInTheVideo()
    {
        var album = new LrcLibRecord(1, "Supernova", "aespa", null, 179, false, "album", null);
        var mvLength = new LrcLibRecord(2, "Supernova", "aespa", null, 199, false, "mv", null);
        var longer = new LrcLibRecord(3, "Supernova", "aespa", null, 260, false, "extended", null);
        var tooShort = new LrcLibRecord(4, "Supernova", "aespa", null, 60, false, "snippet", null);

        Assert.Equal(2, LyricsMatching.SelectPlainCandidateForVideo([longer, album, mvLength, tooShort], 197)!.Id);
        Assert.Equal(1, LyricsMatching.SelectPlainCandidateForVideo([longer, album, tooShort], 197)!.Id);
        Assert.Null(LyricsMatching.SelectPlainCandidateForVideo([longer, tooShort], 197));
    }

    // --- YTM attribution ----------------------------------------------------------------------

    [Theory]
    [InlineData("\"Source: LyricFind\"")]
    [InlineData("{ \"runs\": [ { \"text\": \"Source: \" }, { \"text\": \"LyricFind\" } ] }")]
    public void YtmSyncedLyrics_ReadSourceMessage(string sourceMessage)
    {
        var json = $$"""
            { "contents": { "elementRenderer": { "newElement": { "type": { "componentType": { "model": {
              "timedLyricsModel": { "lyricsData": {
                "timedLyricsData": [ { "lyricLine": "first", "cueRange": { "startTimeMilliseconds": "1500" } } ],
                "sourceMessage": {{sourceMessage}}
              } } } } } } } } }
            """;

        var result = YtmLyricsParser.Parse(json);

        Assert.True(result.HasSynced);
        Assert.Equal("LyricFind", result.Attribution);
    }
}
