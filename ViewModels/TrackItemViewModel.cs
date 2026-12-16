using System.Collections.ObjectModel;
using Boombox.Core;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;

namespace Boombox.ViewModels;

/// <summary>A play history entry was removed on the server, using this feedback token.</summary>
public sealed record HistoryEntryRemovedMessage(string FeedbackToken);

public sealed partial class TrackItemViewModel : ObservableObject
{
    public Track Track { get; private set; }

    // Settable so a playlist can renumber its rows after a move or removal.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IndexText))]
    public partial int IndexNumber { get; set; }

    // Album rows keep the server's track number; other lists count 1..N.
    public string IndexText => Track.IndexText ?? (IndexNumber > 0 ? IndexNumber.ToString() : string.Empty);
    public bool IsAvailable => Track.IsAvailable;
    public bool HasRank => !string.IsNullOrWhiteSpace(Track.RankText);
    public string RankText => Track.RankText ?? string.Empty;
    public bool IsRankUp => Track.RankTrend == "up";
    public bool IsRankDown => Track.RankTrend == "down";
    public bool IsRankSame => Track.RankTrend == "same";
    public string VideoId => Track.VideoId;
    public string Title => Track.Title;
    public string Subtitle => string.Concat(SubtitleRuns.Select(static r => r.Text));

    public IReadOnlyList<TextLink> SubtitleRuns
    {
        get
        {
            var runs = BuildTrackMetaRuns(Track);
            if (string.IsNullOrWhiteSpace(Track.PlayCountText))
            {
                return runs;
            }

            // Some songs have no artist or album here, e.g. next to an artist's search result.
            var separator = runs.Count > 0 ? " · " : string.Empty;
            return runs.Append(new TextLink($"{separator}{Track.PlayCountText}")).ToList();
        }
    }

    /// <summary>
    /// Columns of a wide song list (the 노래 filter): 0 one line of everything, 1 the album in a column
    /// of its own, 2 the album and the play count. Set by the list from its width.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayRuns))]
    [NotifyPropertyChangedFor(nameof(PlaysColumnText))]
    public partial int ListColumns { get; set; }

    /// <summary>The line under the title: without what the list shows in columns.</summary>
    public IReadOnlyList<TextLink> DisplayRuns => ListColumns switch
    {
        0 => SubtitleRuns,
        1 when !string.IsNullOrWhiteSpace(Track.PlayCountText) => ArtistRuns.Append(new TextLink($" · {Track.PlayCountText}")).ToList(),
        _ => ArtistRuns
    };

    public IReadOnlyList<TextLink> ArtistRuns => BuildTrackMetaRuns(Track with { Album = null });

    public IReadOnlyList<TextLink> AlbumRuns => Track.Album is { Title.Length: > 0 } album
        ? [new TextLink(album.Title, BrowseItemKind.Album, album.BrowseId)]
        : Array.Empty<TextLink>();

    public bool HasPlayCount => !string.IsNullOrWhiteSpace(Track.PlayCountText);

    public string PlaysColumnText => ListColumns >= 2 ? Track.PlayCountText ?? string.Empty : string.Empty;

    public string ArtistOnly => Track.ArtistsDisplay;
    public string AlbumTitle => Track.Album?.Title ?? string.Empty;
    public string AlbumSubtitle => Track.Album is { Title.Length: > 0 } album
        ? $"{album.Title} · {Track.ArtistsDisplay}"
        : Track.ArtistsDisplay;
    public string DurationText => UiFormat.FormatTime(Track.Duration);
    public bool HasDuration => Track.Duration > TimeSpan.Zero;

    /// <summary>Empty, not "0:00", when the length isn't known (e.g. an artist's top songs).</summary>
    public string DurationLabel => HasDuration ? DurationText : string.Empty;
    public string? ThumbnailUrl => Track.ThumbnailUrl;

    /// <summary>A music video, user video or podcast episode (a 16:9 picture).</summary>
    public bool IsWideMedia => MusicVideoTypes.IsWideMedia(Track.MusicVideoType);

    /// <summary>
    /// Draw the picture 16:9 instead of a square crop. Set by the list, only when every row in it is
    /// wide, so a list never mixes the two widths.
    /// </summary>
    public bool UseWideThumbnail { get; set; }

    public string? SetVideoId => Track.SetVideoId;
    public bool CanRemoveFromPlaylist { get; }

    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LikeGlyph))]
    [NotifyPropertyChangedFor(nameof(LikeLabel))]
    public partial bool IsLiked { get; set; }

    public string LikeGlyph => IsLiked ? "" : ""; // HeartFill : Heart
    public string LikeLabel => IsLiked ? Loc.Get("Player_Unlike") : Loc.Get("Player_AddLike");

    public bool IsExplicit => Track.IsExplicit;

    public TrackItemViewModel(Track track, bool isPlaying = false, int indexNumber = 0, bool canRemoveFromPlaylist = false)
    {
        Track = track;
        IndexNumber = indexNumber;
        CanRemoveFromPlaylist = canRemoveFromPlaylist && !string.IsNullOrWhiteSpace(track.SetVideoId);
        IsPlaying = isPlaying;
        IsLiked = track.IsLiked;

        // Follow like changes made anywhere (player bar, menus, other pages). Weak registration:
        // rows don't need to unregister when their list goes away.
        WeakReferenceMessenger.Default.Register<TrackItemViewModel, TrackLikeChangedMessage>(
            this,
            static (row, message) =>
            {
                if (string.Equals(row.VideoId, message.VideoId, StringComparison.Ordinal) && row.IsLiked != message.IsLiked)
                {
                    row.UpdateLike(message.IsLiked);
                }
            });
    }

    public void UpdateLike(bool isLiked)
    {
        IsLiked = isLiked;
        Track = Track with { IsLiked = isLiked };
    }

    // ListViewItem uses the item's ToString() as its UI Automation name.
    public override string ToString() =>
        string.IsNullOrEmpty(ArtistOnly) ? Title : $"{Title}, {ArtistOnly}";

    /// <summary>
    /// "Artist A, Artist B · Album" as runs, with each artist / the album linked when it has a
    /// browse id. Same text as <see cref="UiFormat.JoinTrackMeta"/>.
    /// </summary>
    public static IReadOnlyList<TextLink> BuildTrackMetaRuns(Track track)
    {
        var runs = new List<TextLink>();
        for (var i = 0; i < track.Artists.Count; i++)
        {
            if (i > 0)
            {
                runs.Add(new TextLink(", "));
            }

            var artist = track.Artists[i];
            runs.Add(new TextLink(artist.Name, BrowseItemKind.Artist, artist.BrowseId));
        }

        if (track.Album is { Title.Length: > 0 } album)
        {
            if (runs.Count > 0)
            {
                runs.Add(new TextLink(" · "));
            }

            runs.Add(new TextLink(album.Title, BrowseItemKind.Album, album.BrowseId));
        }

        return runs;
    }
}

public sealed partial class MoodChipViewModel : ObservableObject
{
    public string Label { get; }
    public string? BrowseParams { get; }
    public string AutomationId { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public MoodChipViewModel(string label, string? browseParams, bool isSelected = false, string automationPrefix = "HomeMoodChip")
    {
        AutomationId = $"{automationPrefix}_{label}";
        Label = label;
        BrowseParams = browseParams;
        IsSelected = isSelected;
    }
}

public sealed partial class BrowseCardViewModel : ObservableObject
{
    public BrowseItem Item { get; }

    public BrowseItemKind Kind => Item.Kind;
    public string Title => Item.Title;
    public string Subtitle => Item.Subtitle ?? string.Empty;

    // Subtitle with artist / album / playlist names as links; plain text when the feed had no runs.
    public IReadOnlyList<TextLink> SubtitleRuns => Item.SubtitleRuns ?? new[] { new TextLink(Subtitle) };
    public string? ThumbnailUrl => Item.ThumbnailUrl;

    /// <summary>Mood / genre buttons: ARGB colour of the stripe on the left edge.</summary>
    public uint? StripeColor => Item.StripeColor;
    public string? BrowseId => Item.BrowseId;
    public string? BrowseParams => Item.BrowseParams;
    public string? PlaylistId => Item.PlaylistId;
    public Track? Track => Item.Track;
    public bool HasTrack => Item.Track is not null;

    /// <summary>The same song as a list row; null when this isn't a song.</summary>
    public TrackItemViewModel? TrackRow { get; }
    public bool IsArtist => Item.Kind == BrowseItemKind.Artist;
    public bool IsTrack => Item.Kind == BrowseItemKind.Track;
    public bool IsVideo => Item.IsVideo && !IsArtist;

    // ⋮ menu: track actions, or open / open-in-browser for anything navigable.
    public bool HasContextMenu => HasTrack
        || !string.IsNullOrWhiteSpace(Item.BrowseId)
        || !string.IsNullOrWhiteSpace(Item.PlaylistId);

    // Hover ▶ only where clicking the card starts playback (tracks); other cards navigate.
    public bool ShowsPlayOnHover => HasTrack || Kind == BrowseItemKind.Mix;

    /// <summary>Every ▶ is drawn on the same scrim, whether it's the card's own or a separate button.</summary>
    public bool ShowsHoverScrim => ShowsPlayOnHover || ShowsPlayButton;

    // Albums/playlists open on click; a separate ▶ button on hover plays them.
    public bool ShowsPlayButton => IsCollection;
    public bool IsCollection => Kind is BrowseItemKind.Album or BrowseItemKind.Playlist &&
        (!string.IsNullOrWhiteSpace(Item.PlaylistId) || !string.IsNullOrWhiteSpace(Item.BrowseId));

    // Square cards: 160px artwork. Video cards: 16:9 at the same height (284x160)
    // so mixed shelves keep a uniform row height.
    public const double ArtworkHeight = 160;
    public double ArtworkWidth => IsVideo ? 284 : ArtworkHeight;
    public int ArtworkDecodeWidth => IsVideo ? 568 : 320;
    // Artists render as a circle in the same 160x160 slot.
    public double ArtworkCornerRadius => IsArtist ? ArtworkHeight / 2 : 6;
    public string PlaceholderGlyph => IsVideo ? "" : ""; // Video : Audio

    public BrowseCardViewModel(BrowseItem item, bool createTrackRow = false)
    {
        Item = item;
        TrackRow = createTrackRow && item.Track is { } track ? new TrackItemViewModel(track) : null;
    }
}

public sealed class TrackColumnViewModel
{
    public ObservableCollection<TrackItemViewModel> Tracks { get; }

    public TrackColumnViewModel(IEnumerable<TrackItemViewModel> tracks)
    {
        Tracks = new ObservableCollection<TrackItemViewModel>(tracks);
    }
}

public sealed class BrowseSectionViewModel
{
    public string Title { get; }
    public string Strapline { get; }
    public bool HasStrapline => !string.IsNullOrWhiteSpace(Strapline);
    public string? MoreBrowseId { get; }
    public string? MoreParams { get; }
    public string? MoreSearchParams { get; }
    public bool HasMore => !string.IsNullOrWhiteSpace(MoreBrowseId) || !string.IsNullOrWhiteSpace(MoreSearchParams);
    public BrowseSectionLayout Layout { get; }
    public bool IsTrackList { get; }
    public bool IsCarousel => !IsTrackList;

    /// <summary>모두 재생 is worth showing: more than one song.</summary>
    public bool CanPlayAll => Tracks.Count > 1;

    /// <summary>Search results of any kind, shown as one list (see BrowseSection.IsLooseRows).</summary>
    public bool IsLooseRows { get; }

    /// <summary>Mood / genre buttons (text with a colour stripe, no artwork).</summary>
    public bool IsCategoryGrid => Layout == BrowseSectionLayout.CategoryGrid;

    /// <summary>Category buttons in rows that wrap, instead of a shelf that scrolls sideways.</summary>
    public bool WrapsItems { get; }
    public int ItemsPerColumn { get; }
    public ObservableCollection<BrowseCardViewModel> Items { get; }
    public ObservableCollection<TrackItemViewModel> Tracks { get; }
    public ObservableCollection<TrackColumnViewModel> TrackColumns { get; }

    public BrowseSectionViewModel(
        BrowseSection section,
        int maxItems = 24,
        string? playingVideoId = null,
        int maxTrackListItems = 24,
        int itemsPerColumn = 4)
    {
        IsLooseRows = section.IsLooseRows;
        Title = !string.IsNullOrWhiteSpace(section.Title) ? section.Title
            : Loc.Get(IsLooseRows ? "Search_OtherResults" : "Common_Recommended");
        Strapline = section.Strapline ?? string.Empty;
        MoreBrowseId = section.MoreBrowseId;
        MoreParams = section.MoreParams;
        MoreSearchParams = section.MoreSearchParams;
        Layout = section.Layout;
        WrapsItems = section.ItemsPerColumn is null;
        ItemsPerColumn = section.ItemsPerColumn ?? 1;

        var playableTracks = section.Items
            .Where(static i => i.Track is not null)
            .Select(static i => i.Track!)
            .ToList();

        // A track list shows only songs, so loose rows use it only when they are all songs.
        IsTrackList = section.Layout == BrowseSectionLayout.TrackList && playableTracks.Count > 0 &&
            (!IsLooseRows || playableTracks.Count == section.Items.Count);

        Items = new ObservableCollection<BrowseCardViewModel>(
            // Category buttons have no artwork to load, and loose rows have no "more" page, so the
            // preview cut doesn't apply to them.
            section.Items.Take(IsCategoryGrid || IsLooseRows ? int.MaxValue : maxItems)
                .Select(i => new BrowseCardViewModel(i, createTrackRow: IsLooseRows)));
        SyncPlayingTrack(Items, playingVideoId);

        var trackVms = IsTrackList
            ? playableTracks
                .Take(maxTrackListItems)
                .Select((t, idx) => new TrackItemViewModel(
                    t,
                    isPlaying: string.Equals(t.VideoId, playingVideoId, StringComparison.Ordinal),
                    indexNumber: idx + 1))
                .ToList()
            : [];

        Tracks = new ObservableCollection<TrackItemViewModel>(trackVms);

        // A list of only videos / episodes shows their 16:9 pictures; a mixed list stays square.
        MarkWideThumbnails(trackVms);
        MarkWideThumbnails(Items.Select(static c => c.TrackRow).OfType<TrackItemViewModel>().ToList());

        var colSize = Math.Max(1, itemsPerColumn);
        TrackColumns = new ObservableCollection<TrackColumnViewModel>(
            trackVms.Chunk(colSize).Select(static chunk => new TrackColumnViewModel(chunk)));
    }

    /// <summary>Sets <see cref="TrackItemViewModel.UseWideThumbnail"/> on every row when all of them are wide.</summary>
    public static void MarkWideThumbnails(IReadOnlyCollection<TrackItemViewModel> rows)
    {
        var wide = rows.Count > 0 && rows.All(static r => r.IsWideMedia);
        foreach (var row in rows)
        {
            row.UseWideThumbnail = wide;
        }
    }

    /// <summary>
    /// Removes a track row and moves the following ones up, so the columns stay full and the
    /// shelf keeps its scroll position.
    /// </summary>
    public void RemoveTrack(TrackItemViewModel track)
    {
        Tracks.Remove(track);
        var column = 0;
        while (column < TrackColumns.Count && !TrackColumns[column].Tracks.Remove(track))
        {
            column++;
        }

        for (; column + 1 < TrackColumns.Count; column++)
        {
            var next = TrackColumns[column + 1].Tracks;
            var moved = next[0];
            next.RemoveAt(0);
            TrackColumns[column].Tracks.Add(moved);
        }

        if (TrackColumns.Count > 0 && TrackColumns[^1].Tracks.Count == 0)
        {
            TrackColumns.RemoveAt(TrackColumns.Count - 1);
        }
    }

    public void SyncPlayingTrack(string? playingVideoId)
    {
        foreach (var track in Tracks)
        {
            track.IsPlaying = string.Equals(track.VideoId, playingVideoId, StringComparison.Ordinal);
        }

        SyncPlayingTrack(Items, playingVideoId);
    }

    private static void SyncPlayingTrack(IEnumerable<BrowseCardViewModel> cards, string? playingVideoId)
    {
        foreach (var row in cards.Select(static c => c.TrackRow).OfType<TrackItemViewModel>())
        {
            row.IsPlaying = string.Equals(row.VideoId, playingVideoId, StringComparison.Ordinal);
        }
    }
}

public sealed partial class QueueItemViewModel : ObservableObject
{
    public Track Track { get; }
    public int QueueIndex { get; set; }

    public string VideoId => Track.VideoId;
    public string Title => Track.Title;
    public string Subtitle => Track.ArtistsDisplay;
    public string DurationText => UiFormat.FormatTime(Track.Duration);
    public bool HasDuration => Track.Duration > TimeSpan.Zero;
    public string? ThumbnailUrl => Track.ThumbnailUrl;

    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    /// <summary>Comes before the current song.</summary>
    [ObservableProperty]
    public partial bool IsPlayed { get; set; }

    public QueueItemViewModel(Track track, int queueIndex, int currentIndex)
    {
        Track = track;
        UpdatePosition(queueIndex, currentIndex);
    }

    public void UpdatePosition(int queueIndex, int currentIndex)
    {
        QueueIndex = queueIndex;
        IsCurrent = queueIndex == currentIndex;
        IsPlayed = queueIndex < currentIndex;
    }

    // ListViewItem uses the item's ToString() as its UI Automation name.
    public override string ToString() =>
        string.IsNullOrEmpty(Subtitle) ? Title : $"{Title}, {Subtitle}";
}
