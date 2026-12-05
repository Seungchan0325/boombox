using Boombox.Core.Models;

namespace Boombox.ViewModels;

/// <summary>
/// Whether a playlist card is in the library, for its context menu. Cards carry no saved state;
/// the library's playlist list (FEmusic_liked_playlists, which includes saved playlists) does.
/// Albums aren't in that list, so their state isn't known without loading the album page.
/// </summary>
public static class LibraryMembership
{
    /// <returns>true / false when known; null when it isn't (an album, or the list not loaded).</returns>
    public static bool? IsInLibrary(BrowseItem item, IEnumerable<PlaylistSummary> libraryPlaylists, bool libraryLoaded)
    {
        if (!libraryLoaded || item.Kind != BrowseItemKind.Playlist || PlaylistIdOf(item) is not { } playlistId)
        {
            return null;
        }

        return libraryPlaylists.Any(p => string.Equals(PlaylistIdOf(p.PlaylistId), playlistId, StringComparison.Ordinal));
    }

    private static string? PlaylistIdOf(BrowseItem item)
        => PlaylistIdOf(item.PlaylistId) ?? PlaylistIdOf(item.BrowseId);

    // Playlist ids appear bare (PL..., OLAK5uy_...) or as their browse id (VLPL...).
    private static string? PlaylistIdOf(string? id)
        => string.IsNullOrWhiteSpace(id) ? null
            : id.StartsWith("VL", StringComparison.Ordinal) ? id[2..]
            : id.StartsWith("MPREb_", StringComparison.Ordinal) ? null
            : id;
}
