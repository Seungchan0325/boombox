using Boombox.Controls;
using Boombox.Core;
using Xunit;

namespace Boombox.Tests;

public sealed class BrowsePagesTests
{
    [Theory]
    // Explore pages, wherever they were opened from
    [InlineData(null, AppSection.None, AppSection.Explore)]
    [InlineData("FEmusic_explore", AppSection.Home, AppSection.Explore)]
    [InlineData("FEmusic_charts", AppSection.Home, AppSection.Explore)]
    [InlineData("FEmusic_new_releases", AppSection.None, AppSection.Explore)]
    [InlineData("FEmusic_new_releases_albums", AppSection.Home, AppSection.Explore)]
    [InlineData("FEmusic_moods_and_genres_category", AppSection.Library, AppSection.Explore)]
    // The history is part of Library, also when opened from the account menu
    [InlineData("FEmusic_history", AppSection.Explore, AppSection.Library)]
    // Anything else stays in the section it was opened from
    [InlineData("FEmusic_listen_again", AppSection.Home, AppSection.Home)]
    [InlineData("FEmusic_listen_again", AppSection.None, AppSection.None)]
    [InlineData("MPADUCartist", AppSection.Library, AppSection.Library)]
    [InlineData("MPADUCartist", AppSection.Explore, AppSection.Explore)]
    [InlineData("FEmusic_chartsomething", AppSection.Home, AppSection.Home)]
    public void SectionOf_PrefersTheBrowseIdOverWhereItWasOpened(string? browseId, AppSection openedFrom, AppSection expected)
    {
        Assert.Equal(expected, BrowsePages.SectionOf(browseId, openedFrom));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("FEmusic_explore", null)]
    [InlineData("FEmusic_history", null)]
    [InlineData("FEmusic_new_releases", BrowsePages.NewReleases)]
    [InlineData("FEmusic_new_releases_albums", BrowsePages.NewReleases)]
    [InlineData("FEmusic_new_releases_videos", null)]
    [InlineData("FEmusic_charts", BrowsePages.Charts)]
    [InlineData("FEmusic_moods_and_genres", BrowsePages.Moods)]
    [InlineData("FEmusic_moods_and_genres_category", BrowsePages.Moods)]
    public void ShortcutOf_CoversSubPages(string? browseId, string? expected)
    {
        Assert.Equal(expected, BrowsePages.ShortcutOf(browseId));
    }

    [Fact]
    public void CardRows_KeepWideCardsWholeAndWrap()
    {
        // 160 + 16 + 284 = 460 fits exactly; the next card starts a new row.
        Assert.Equal([0, 2, 4], CardRows.Pack([160, 284, 160, 160, 284], 16, 460));

        // A card wider than the page still gets a row of its own.
        Assert.Equal([0, 1, 2], CardRows.Pack([160, 284, 160], 16, 200));
        Assert.Empty(CardRows.Pack([], 16, 460));
    }
}
