using Boombox.Core;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Boombox.ViewModels;

public sealed partial class TrackItemViewModel : ObservableObject
{
    public Track Track { get; }

    public string VideoId => Track.VideoId;
    public string Title => Track.Title;
    public string Subtitle => UiFormat.JoinTrackMeta(Track);
    public string ArtistOnly => Track.ArtistsDisplay;
    public string AlbumSubtitle => Track.Album is { Title.Length: > 0 } album
        ? $"{album.Title} · {Track.ArtistsDisplay}"
        : Track.ArtistsDisplay;
    public string DurationText => UiFormat.FormatTime(Track.Duration);
    public string? ThumbnailUrl => Track.ThumbnailUrl;

    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    public TrackItemViewModel(Track track, bool isPlaying = false)
    {
        Track = track;
        IsPlaying = isPlaying;
    }
}

public sealed partial class MoodChipViewModel : ObservableObject
{
    public string Label { get; }
    public string SearchQuery { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public MoodChipViewModel(string label, string searchQuery, bool isSelected = false)
    {
        Label = label;
        SearchQuery = searchQuery;
        IsSelected = isSelected;
    }
}
