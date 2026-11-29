namespace Boombox.Integration;

public enum JumpTargetKind
{
    Playlist
}

public sealed record JumpTarget(JumpTargetKind Kind, string Id);

/// <summary>
/// Launch-argument format shared by the JumpList, toasts and single-instance redirection
/// (04-app-architecture.md §5.2): <c>--jump playlist:{browseId}</c>.
/// </summary>
public static class JumpListArguments
{
    public const string Switch = "--jump";
    public const string LikedMusicBrowseId = "VLLM";
    private const string PlaylistPrefix = "playlist:";

    public static string ForPlaylist(string browseId) => $"{Switch} {PlaylistPrefix}{browseId}";

    public static bool TryParse(string? arguments, out JumpTarget? target)
    {
        target = null;
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return false;
        }

        var tokens = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < tokens.Length - 1; i++)
        {
            if (!tokens[i].Equals(Switch, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = tokens[i + 1].Trim('"');
            if (value.StartsWith(PlaylistPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var id = value[PlaylistPrefix.Length..];
                if (IsSafeBrowseId(id))
                {
                    target = new JumpTarget(JumpTargetKind.Playlist, id);
                    return true;
                }
            }

            return false;
        }

        return false;
    }

    public static bool TryParse(IEnumerable<string>? argv, out JumpTarget? target)
    {
        target = null;
        return argv is not null && TryParse(string.Join(' ', argv), out target);
    }

    /// <summary>InnerTube browse ids are URL-safe base64-ish tokens; reject anything else coming from a command line.</summary>
    private static bool IsSafeBrowseId(string id)
    {
        if (id.Length is 0 or > 128)
        {
            return false;
        }

        foreach (var c in id)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Most-recent-first list of opened collections, deduplicated, capped (JumpList "최근 재생목록").</summary>
public static class RecentCollectionList
{
    public const int MaxEntries = 5;

    public static List<Core.Models.RecentCollectionEntry> Push(
        IEnumerable<Core.Models.RecentCollectionEntry> current,
        string browseId,
        string? title,
        int maxEntries = MaxEntries)
    {
        var list = current.ToList();
        if (string.IsNullOrWhiteSpace(browseId) ||
            string.Equals(browseId, JumpListArguments.LikedMusicBrowseId, StringComparison.OrdinalIgnoreCase))
        {
            // "좋아요 표시한 음악" is always pinned separately.
            return list;
        }

        var existing = list.FindIndex(e => string.Equals(e.BrowseId, browseId, StringComparison.Ordinal));
        var resolvedTitle = !string.IsNullOrWhiteSpace(title)
            ? title.Trim()
            : existing >= 0 ? list[existing].Title : string.Empty;
        if (existing >= 0)
        {
            list.RemoveAt(existing);
        }

        if (string.IsNullOrWhiteSpace(resolvedTitle))
        {
            // A JumpList item needs a readable name; skip until we know one.
            return list;
        }

        list.Insert(0, new Core.Models.RecentCollectionEntry(browseId, resolvedTitle));
        if (list.Count > maxEntries)
        {
            list.RemoveRange(maxEntries, list.Count - maxEntries);
        }

        return list;
    }
}
