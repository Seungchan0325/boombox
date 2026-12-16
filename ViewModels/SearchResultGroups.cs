using Boombox.Core;
using Boombox.Core.Models;

namespace Boombox.ViewModels;

/// <summary>
/// Splits the search results that come outside any shelf (songs, videos, albums, artists and
/// podcasts in one list) into titled groups of one kind, in a fixed music-first order.
/// </summary>
public static class SearchResultGroups
{
    public enum Group
    {
        Songs,
        Videos,
        Collections,
        Artists,
        Podcasts
    }

    /// <summary>Groups of this many cards or more are a card shelf; smaller ones are rows.</summary>
    public const int MinCardsForShelf = 3;

    /// <summary>Rows a song / video / podcast group shows when its filter has the rest.</summary>
    public const int PreviewRows = 5;

    // The filter behind each group's 더보기: a chip's search params start with the filter's id
    // ("EgWKAQ" + two characters). The page's chips are the server's or the fallback ones.
    private static readonly (Group Group, string Prefix)[] FilterIds =
    [
        (Group.Songs, "EgWKAQII"),
        (Group.Videos, "EgWKAQIQ"),
        (Group.Collections, "EgWKAQIY"),
        (Group.Artists, "EgWKAQIg"),
        (Group.Podcasts, "EgWKAQJI")
    ];

    /// <summary>A filter whose results are cards (albums, artists, playlists, podcasts), not rows.</summary>
    public static bool IsCardFilter(string? filterParams)
        => filterParams is not null &&
           !filterParams.StartsWith("EgWKAQII", StringComparison.Ordinal) && // songs
           !filterParams.StartsWith("EgWKAQIQ", StringComparison.Ordinal) && // videos
           !filterParams.StartsWith("EgWKAQJI", StringComparison.Ordinal);   // episodes

    public static Group Classify(BrowseItem item)
        => item.Kind switch
        {
            BrowseItemKind.Track when string.Equals(
                item.Track?.MusicVideoType, MusicVideoTypes.PodcastEpisode, StringComparison.Ordinal) => Group.Podcasts,
            BrowseItemKind.Track when item.IsVideo || MusicVideoTypes.IsWideMedia(item.Track?.MusicVideoType) => Group.Videos,
            BrowseItemKind.Track => Group.Songs,
            BrowseItemKind.Album or BrowseItemKind.Playlist or BrowseItemKind.Mix => Group.Collections,
            BrowseItemKind.Artist => Group.Artists,
            // Podcast shows come as browse pages of their own.
            _ => Group.Podcasts
        };

    /// <summary>
    /// The groups of <paramref name="looseRows"/>, without empty ones, duplicates or the top result.
    /// </summary>
    /// <param name="chips">The search's filter chips (params), to find each group's 더보기.</param>
    public static IReadOnlyList<BrowseSection> Split(
        BrowseSection looseRows,
        IEnumerable<string?> chips,
        string? topResultId = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(topResultId))
        {
            seen.Add(topResultId);
        }

        var groups = new Dictionary<Group, List<BrowseItem>>();
        foreach (var item in looseRows.Items)
        {
            if (Key(item) is { } key && !seen.Add(key))
            {
                continue;
            }

            var group = Classify(item);
            if (!groups.TryGetValue(group, out var items))
            {
                groups[group] = items = [];
            }

            items.Add(item);
        }

        var chipParams = chips.OfType<string>().ToList();
        var result = new List<BrowseSection>();
        foreach (var group in Enum.GetValues<Group>())
        {
            if (!groups.TryGetValue(group, out var items))
            {
                continue;
            }

            var more = MoreParams(group, chipParams);
            var asShelf = group is Group.Collections or Group.Artists && items.Count >= MinCardsForShelf;
            if (!asShelf && more is not null && items.Count > PreviewRows)
            {
                items = items.Take(PreviewRows).ToList();
            }

            result.Add(new BrowseSection(Loc.Get(TitleKey(group)), items)
            {
                IsLooseRows = !asShelf,
                MoreSearchParams = more
            });
        }

        return result;
    }

    public static string TitleKey(Group group) => group switch
    {
        Group.Songs => "Search_GroupSongs",
        Group.Videos => "Search_GroupVideos",
        Group.Collections => "Search_GroupCollections",
        Group.Artists => "Search_GroupArtists",
        _ => "Search_GroupPodcasts"
    };

    /// <summary>
    /// In a grid of one kind, every subtitle starts with the same type ("아티스트 • 구독자 …",
    /// "앨범 • 아이유 • 2017"): drop that part, so the rest has room.
    /// </summary>
    public static IReadOnlyList<BrowseItem> WithoutSharedTypeLabel(IReadOnlyList<BrowseItem> items)
    {
        var label = items.Count >= 2 ? LeadingLabel(items[0]) : null;
        var strip = label is not null && items.All(i => string.Equals(LeadingLabel(i), label, StringComparison.Ordinal));
        return items.Select(i =>
        {
            if (i.SubtitleRuns is not { Count: > 0 } runs)
            {
                return i;
            }

            var kept = (strip ? runs.Skip(2) : runs).Select(static r => r with { Text = KeepNumbersWithUnits(r.Text) }).ToList();
            return i with
            {
                SubtitleRuns = kept,
                Subtitle = string.Concat(kept.Select(static r => r.Text))
            };
        }).ToList();
    }

    /// <summary>
    /// Glues a number to the Hangul unit after it ("2019년", "1천만명"), so a two-line subtitle
    /// never breaks between them.
    /// </summary>
    public static string KeepNumbersWithUnits(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length + 4);
        for (var i = 0; i < text.Length; i++)
        {
            builder.Append(text[i]);
            if (i + 1 < text.Length && char.IsAsciiDigit(text[i]) && IsHangul(text[i + 1]))
            {
                builder.Append('\u2060');
            }
        }

        return builder.ToString();
    }

    private static bool IsHangul(char c) => c is >= '\uAC00' and <= '\uD7A3';

    /// <summary>
    /// The type a subtitle starts with ("아티스트" of "아티스트 • 월간 시청자 …") and the rest of it; no
    /// label when the subtitle doesn't start that way.
    /// </summary>
    public static (string? Label, IReadOnlyList<TextLink> Details) SplitTypeLabel(BrowseItem item)
        => LeadingLabel(item) is { } label
            ? (label, item.SubtitleRuns!.Skip(2).ToList())
            : (null, item.SubtitleRuns ?? (item.Subtitle is { Length: > 0 } text ? new List<TextLink> { new(text) } : new List<TextLink>()));

    private static string? LeadingLabel(BrowseItem item)
        => item.SubtitleRuns is { Count: > 2 } runs && !runs[0].IsLink && runs[1].Text.Trim() == "•"
            ? runs[0].Text
            : null;

    private static string? MoreParams(Group group, IReadOnlyList<string> chipParams)
    {
        var prefix = FilterIds.First(f => f.Group == group).Prefix;
        return chipParams.FirstOrDefault(p => p.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static string? Key(BrowseItem item)
        => item.Track?.VideoId ?? item.BrowseId ?? item.PlaylistId;
}
