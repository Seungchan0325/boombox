using Boombox.Core.Models;

namespace Boombox.Core;

/// <summary>Follows a collection's track-list continuations to the end.</summary>
public static class CollectionPaging
{
    /// <summary>A safety stop: 100 pages is about 10,000 tracks, YouTube Music's playlist limit.</summary>
    public const int MaxPages = 100;

    /// <summary>
    /// Tracks of every page from <paramref name="continuation"/> on, in order. Stops at an empty
    /// page, at a token already seen (the server repeating itself) or after <see cref="MaxPages"/>.
    /// A page that fails ends the list with what was loaded so far; only the first one throws.
    /// </summary>
    public static async Task<IReadOnlyList<Track>> LoadAllAsync(
        string continuation,
        Func<string, CancellationToken, Task<CollectionDetail>> fetchPage,
        CancellationToken cancellationToken = default)
    {
        var tracks = new List<Track>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? token = continuation;
        for (var page = 0; page < MaxPages && !string.IsNullOrWhiteSpace(token) && seen.Add(token); page++)
        {
            CollectionDetail detail;
            try
            {
                detail = await fetchPage(token, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (page > 0 && ex is not OperationCanceledException)
            {
                DiagLog.Write("Collection", $"Loading more tracks stopped at page {page + 1}: {ex.Message}");
                break;
            }

            if (detail.Tracks.Count == 0)
            {
                break;
            }

            tracks.AddRange(detail.Tracks);
            token = detail.ContinuationToken;
        }

        return tracks;
    }
}
