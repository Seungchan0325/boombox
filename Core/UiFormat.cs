using Boombox.Core.Models;
using Microsoft.UI.Xaml;

namespace Boombox.Core;

/// <summary>
/// Static x:Bind helper functions for XAML bindings (no IValueConverter reflection overhead).
/// </summary>
public static class UiFormat
{
    public static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
        {
            time = TimeSpan.Zero;
        }

        return time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss")
            : time.ToString(@"m\:ss");
    }

    public static Visibility BoolToVisibility(bool value)
        => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility InverseBoolToVisibility(bool value)
        => value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Filter/mood pill style for the selected or unselected state.</summary>
    public static Style PillStyle(bool isSelected)
        => (Style)Application.Current.Resources[isSelected ? "BoomboxPillAccentButtonStyle" : "BoomboxPillDefaultButtonStyle"];

    /// <summary>UIA ItemStatus for single-select pills, so the selection is announced.</summary>
    public static string SelectedStatus(bool isSelected)
        => isSelected ? "선택됨" : string.Empty;

    public static CornerRadius UniformCornerRadius(double radius)
        => new(radius);

    public static Visibility StringNotEmptyToVisibility(string? text)
        => string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;

    public static bool IsNotEmpty(string? text)
        => !string.IsNullOrWhiteSpace(text);

    public static bool Not(bool value)
        => !value;

    public static string GetInitials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "B";
        }

        var parts = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return string.Concat(char.ToUpperInvariant(parts[0][0]), char.ToUpperInvariant(parts[1][0]));
        }

        var single = parts[0];
        if (single.Length >= 2)
        {
            return string.Concat(char.ToUpperInvariant(single[0]), char.ToUpperInvariant(single[1]));
        }

        return char.ToUpperInvariant(single[0]).ToString();
    }

    public static string PlayPauseGlyph(bool isPlaying)
        => isPlaying ? "\uE769" : "\uE768";

    public static string PlayPauseLabel(bool isPlaying)
        => isPlaying ? "일시정지" : "계속 재생";

    public static string VolumeGlyph(bool isMuted, double volumePercent)
    {
        if (isMuted || volumePercent <= 0.1)
        {
            return "\uE74F";
        }

        if (volumePercent < 33.0)
        {
            return "\uE993";
        }

        if (volumePercent < 67.0)
        {
            return "\uE994";
        }

        return "\uE995";
    }

    public static string JoinTrackMeta(Track? track)
    {
        if (track is null)
        {
            return string.Empty;
        }

        var artist = track.ArtistsDisplay;
        var album = track.Album?.Title;
        if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(album))
        {
            return $"{artist} · {album}";
        }

        return !string.IsNullOrWhiteSpace(artist) ? artist : (album ?? string.Empty);
    }

    public static string RepeatGlyph(RepeatMode mode)
        => mode == RepeatMode.One ? "\uE8ED" : "\uE8EE";

    public static bool IsRepeatActive(RepeatMode mode)
        => mode != RepeatMode.Off;

    public static string RepeatToolTip(RepeatMode mode) => mode switch
    {
        RepeatMode.All => "전체 반복 켜짐",
        RepeatMode.One => "한 곡 반복 켜짐",
        _ => "반복 꺼짐"
    };

    public static string LikeGlyph(bool isLiked)
        => isLiked ? "\uEB52" : "\uEB51";

    public static string LikeToolTip(bool isLiked)
        => isLiked ? "좋아요 취소" : "좋아요";

    public static string ShuffleToolTip(bool isShuffleEnabled)
        => isShuffleEnabled ? "셔플 켜짐" : "셔플 꺼짐";
}
