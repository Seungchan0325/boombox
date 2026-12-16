using Boombox.Core.Models;
using Boombox.ViewModels;
using Xunit;

namespace Boombox.Tests;

public sealed class SearchResultGroupsTests
{
    private const string SongsChip = "EgWKAQIIAWoMEAMQBBAJEAoQBRAV";
    private const string VideosChip = "EgWKAQIQAWoMEAMQBBAJEAoQBRAV";
    private const string AlbumsChip = "EgWKAQIYAWoMEAMQBBAJEAoQBRAV";

    private static BrowseItem Song(string id, string? type = MusicVideoTypes.Atv)
        => new(BrowseItemKind.Track, id, Track: new Track(id, id, []) { MusicVideoType = type });

    private static BrowseItem Card(BrowseItemKind kind, string id) => new(kind, id, BrowseId: id);

    private static BrowseSection Loose(params BrowseItem[] items) => new("", items) { IsLooseRows = true };

    [Fact]
    public void Split_GroupsByKind_InMusicFirstOrder()
    {
        var groups = SearchResultGroups.Split(
            Loose(
                Song("ep", MusicVideoTypes.PodcastEpisode),
                Card(BrowseItemKind.Artist, "UCartist"),
                Song("mv", MusicVideoTypes.Omv),
                Card(BrowseItemKind.Album, "MPREalbum"),
                Song("song"),
                Song("ugc", MusicVideoTypes.Ugc),
                Card(BrowseItemKind.Category, "MPSPPshow")),
            chips: []);

        Assert.Equal(
            ["Search_GroupSongs", "Search_GroupVideos", "Search_GroupCollections", "Search_GroupArtists", "Search_GroupPodcasts"],
            groups.Select(static g => g.Title));
        Assert.Equal(["mv", "ugc"], groups[1].Items.Select(static i => i.Title));
        Assert.Equal(["ep", "MPSPPshow"], groups[4].Items.Select(static i => i.Title));
    }

    [Fact]
    public void Split_UnknownVideoType_IsASong()
        => Assert.Equal(SearchResultGroups.Group.Songs, SearchResultGroups.Classify(Song("x", type: null)));

    [Fact]
    public void Split_DropsDuplicatesAndTheTopResult()
    {
        var groups = SearchResultGroups.Split(Loose(Song("top"), Song("a"), Song("a"), Song("b")), chips: [], topResultId: "top");

        Assert.Equal(["a", "b"], Assert.Single(groups).Items.Select(static i => i.Title));
    }

    [Fact]
    public void Split_ThreeOrMoreCards_AreAShelf_FewerAreRows()
    {
        var groups = SearchResultGroups.Split(
            Loose(
                Card(BrowseItemKind.Album, "a1"), Card(BrowseItemKind.Playlist, "p1"), Card(BrowseItemKind.Album, "a2"),
                Card(BrowseItemKind.Artist, "ar1")),
            chips: []);

        Assert.False(groups[0].IsLooseRows);
        Assert.True(groups[1].IsLooseRows);
    }

    [Fact]
    public void Split_MoreGoesToTheMatchingChip_AndOnlyThenCutsThePreview()
    {
        var songs = Enumerable.Range(0, 8).Select(i => Song($"s{i}")).ToArray();
        var videos = Enumerable.Range(0, 8).Select(i => Song($"v{i}", MusicVideoTypes.Omv)).ToArray();

        var groups = SearchResultGroups.Split(Loose([.. songs, .. videos]), chips: [null, SongsChip, AlbumsChip]);

        Assert.Equal(SongsChip, groups[0].MoreSearchParams);
        Assert.Equal(SearchResultGroups.PreviewRows, groups[0].Items.Count);
        Assert.Null(groups[1].MoreSearchParams);
        Assert.Equal(8, groups[1].Items.Count);
    }

    [Fact]
    public void Split_MatchesAServerChipByItsFilterId()
    {
        var serverVideos = "EgWKAQIQAUICCAFqDBAOEAoQAxAEEAkQBQ%3D%3D";

        var groups = SearchResultGroups.Split(Loose(Song("v", MusicVideoTypes.Ugc)), chips: [serverVideos, VideosChip]);

        Assert.Equal(serverVideos, Assert.Single(groups).MoreSearchParams);
    }

    private static BrowseItem Labelled(string title, string label, string rest)
        => new(BrowseItemKind.Artist, title, SubtitleRuns: [new TextLink(label), new TextLink(" • "), new TextLink(rest)]);

    [Fact]
    public void WithoutSharedTypeLabel_DropsTheTypeEveryCardStartsWith()
    {
        var items = SearchResultGroups.WithoutSharedTypeLabel(
            [Labelled("IU", "아티스트", "구독자 1천만명"), Labelled("Suga", "아티스트", "구독자 9백만명")]);

        Assert.Equal(["구독자 1천만명", "구독자 9백만명"], items.Select(static i => i.Subtitle!.Replace("\u2060", "")));
    }

    [Fact]
    public void WithoutSharedTypeLabel_KeepsMixedTypes()
    {
        var items = SearchResultGroups.WithoutSharedTypeLabel(
            [Labelled("A", "앨범", "IU"), Labelled("B", "싱글", "IU")]);

        Assert.All(items, static i => Assert.Equal(3, i.SubtitleRuns!.Count));
    }

    [Fact]
    public void KeepNumbersWithUnits_JoinsANumberToItsHangulUnit()
        => Assert.Equal("2019\u2060년 • IU", SearchResultGroups.KeepNumbersWithUnits("2019년 • IU"));

    [Theory]
    [InlineData(null, false)]
    [InlineData(SongsChip, false)]
    [InlineData(VideosChip, false)]
    [InlineData(AlbumsChip, true)]
    [InlineData("EgeKAQQoAEABagwQAxAEEAkQChAFEBU=", true)]
    public void IsCardFilter_TellsCardsFromRows(string? filter, bool expected)
        => Assert.Equal(expected, SearchResultGroups.IsCardFilter(filter));
}
