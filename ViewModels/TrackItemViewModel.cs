using System.Collections.ObjectModel;
using Boombox.Core;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Boombox.ViewModels;

public sealed partial class TrackItemViewModel : ObservableObject
{
    public Track Track { get; private set; }

    public int IndexNumber { get; }
    public string IndexText => IndexNumber > 0 ? IndexNumber.ToString() : string.Empty;
    public string VideoId => Track.VideoId;
    public string Title => Track.Title;
    public string Subtitle => UiFormat.JoinTrackMeta(Track);
    public string ArtistOnly => Track.ArtistsDisplay;
    public string AlbumTitle => Track.Album?.Title ?? string.Empty;
    public string AlbumSubtitle => Track.Album is { Title.Length: > 0 } album
        ? $"{album.Title} · {Track.ArtistsDisplay}"
        : Track.ArtistsDisplay;
    public string DurationText => UiFormat.FormatTime(Track.Duration);
    public string? ThumbnailUrl => Track.ThumbnailUrl;
    public string? SetVideoId => Track.SetVideoId;
    public bool CanRemoveFromPlaylist { get; }

    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    [ObservableProperty]
    public partial bool IsLiked { get; set; }

    public TrackItemViewModel(Track track, bool isPlaying = false, int indexNumber = 0, bool canRemoveFromPlaylist = false)
    {
        Track = track;
        IndexNumber = indexNumber;
        CanRemoveFromPlaylist = canRemoveFromPlaylist && !string.IsNullOrWhiteSpace(track.SetVideoId);
        IsPlaying = isPlaying;
        IsLiked = track.IsLiked;
    }

    public void UpdateLike(bool isLiked)
    {
        IsLiked = isLiked;
        Track = Track with { IsLiked = isLiked };
    }
}

public sealed partial class MoodChipViewModel : ObservableObject
{
    public string Label { get; }
    public string? BrowseParams { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public MoodChipViewModel(string label, string? browseParams, bool isSelected = false)
    {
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
    public string? ThumbnailUrl => Item.ThumbnailUrl;
    public string? BrowseId => Item.BrowseId;
    public string? BrowseParams => Item.BrowseParams;
    public string? PlaylistId => Item.PlaylistId;
    public Track? Track => Item.Track;
    public bool IsArtist => Item.Kind == BrowseItemKind.Artist;
    public bool IsTrack => Item.Kind == BrowseItemKind.Track;

    public BrowseCardViewModel(BrowseItem item)
    {
        Item = item;
    }
}

public sealed class BrowseSectionViewModel
{
    public string Title { get; }
    public string? MoreBrowseId { get; }
    public string? MoreParams { get; }
    public bool HasMore => !string.IsNullOrWhiteSpace(MoreBrowseId);
    public ObservableCollection<BrowseCardViewModel> Items { get; }

    public BrowseSectionViewModel(BrowseSection section, int maxItems = 12)
    {
        Title = string.IsNullOrWhiteSpace(section.Title) ? "추천" : section.Title;
        MoreBrowseId = section.MoreBrowseId;
        MoreParams = section.MoreParams;
        Items = new ObservableCollection<BrowseCardViewModel>(
            section.Items.Take(maxItems).Select(static i => new BrowseCardViewModel(i)));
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
    public string? ThumbnailUrl => Track.ThumbnailUrl;

    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    public QueueItemViewModel(Track track, int queueIndex, bool isCurrent)
    {
        Track = track;
        QueueIndex = queueIndex;
        IsCurrent = isCurrent;
    }
}
