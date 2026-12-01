namespace Boombox.Core;

/// <summary>The sidebar section a page belongs to; None selects nothing.</summary>
public enum AppSection
{
    None = 0,
    Home = 1,
    Explore = 2,
    Library = 3
}

/// <summary>
/// What ExplorePage is showing. It is used for Explore, its sub pages, the history, and "more"
/// pages opened from anywhere, so the page type alone doesn't say where the user is.
/// </summary>
public static class BrowsePages
{
    public const string Explore = "FEmusic_explore";
    public const string NewReleases = "FEmusic_new_releases";
    public const string Charts = "FEmusic_charts";
    public const string Moods = "FEmusic_moods_and_genres";
    public const string History = "FEmusic_history";

    /// <param name="browseId">Null for the Explore root.</param>
    /// <param name="openedFrom">
    /// Section the page was opened from. It decides for ids that can be opened from anywhere.
    /// </param>
    public static AppSection SectionOf(string? browseId, AppSection openedFrom) => browseId switch
    {
        null or Explore => AppSection.Explore,
        History => AppSection.Library,
        _ when IsOrIsUnder(browseId, NewReleases) || IsOrIsUnder(browseId, Charts) || IsOrIsUnder(browseId, Moods)
            => AppSection.Explore,
        _ => openedFrom
    };

    /// <summary>The Explore shortcut that covers this page, or null.</summary>
    public static string? ShortcutOf(string? browseId) => browseId switch
    {
        // The other new releases page (music videos) isn't what "new albums and singles" covers.
        NewReleases or "FEmusic_new_releases_albums" => NewReleases,
        not null when IsOrIsUnder(browseId, Charts) => Charts,
        not null when IsOrIsUnder(browseId, Moods) => Moods,
        _ => null
    };

    // Sub pages add a suffix: FEmusic_moods_and_genres_category, FEmusic_new_releases_albums...
    private static bool IsOrIsUnder(string browseId, string pageId)
        => browseId.StartsWith(pageId, StringComparison.Ordinal) &&
           (browseId.Length == pageId.Length || browseId[pageId.Length] == '_');
}
