using System.Globalization;
using Boombox.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Boombox.Core;

/// <summary>
/// Static x:Bind helper functions for XAML bindings (no IValueConverter reflection overhead).
/// </summary>
public static class UiFormat
{
    /// <summary>Brush for a server ARGB colour; null (nothing drawn) when there is none.</summary>
    public static Brush? ArgbBrush(uint? argb) => argb is { } value
        ? new SolidColorBrush(Windows.UI.Color.FromArgb(
            (byte)(value >> 24),
            (byte)(value >> 16),
            (byte)(value >> 8),
            (byte)value))
        : null;

    /// <summary>"0 MB", "12.3 MB", "1.50 GB".</summary>
    public static string FormatByteSize(long bytes)
    {
        const double Mb = 1024 * 1024;
        return bytes switch
        {
            <= 0 => "0 MB",
            < 1024L * 1024 * 1024 => $"{bytes / Mb:F1} MB",
            _ => $"{bytes / (Mb * 1024):F2} GB"
        };
    }

    public static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
        {
            time = TimeSpan.Zero;
        }

        // TotalHours, not Hours: "h" in a TimeSpan format drops whole days (25h would read 1:00:00).
        var hours = (long)time.TotalHours;
        return hours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{time.Minutes:00}:{time.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{time.Minutes}:{time.Seconds:00}");
    }

    /// <summary>Left inset for rows that show a chart rank in front of the artwork.</summary>
    public static Thickness RankInset(bool hasRank) => new(hasRank ? 44 : 0, 0, 0, 0);

    /// <summary>Unavailable (greyed-out) rows are drawn faded.</summary>
    public static double AvailabilityOpacity(bool isAvailable) => isAvailable ? 1.0 : 0.45;

    public static Visibility BoolToVisibility(bool value)
        => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility InverseBoolToVisibility(bool value)
        => value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Filter/mood pill style for the selected or unselected state.</summary>
    public static Style PillStyle(bool isSelected)
        => (Style)Application.Current.Resources[isSelected ? "BoomboxPillAccentButtonStyle" : "BoomboxPillDefaultButtonStyle"];

    /// <summary>UIA ItemStatus for single-select pills, so the selection is announced.</summary>
    public static string SelectedStatus(bool isSelected)
        => isSelected ? Loc.Get("State_Selected") : string.Empty;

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

        // Text elements, not chars: an emoji or other surrogate pair must not be cut in half.
        static string FirstElement(string text) => StringInfo.GetNextTextElement(text, 0).ToUpperInvariant();

        var parts = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return FirstElement(parts[0]) + FirstElement(parts[1]);
        }

        var single = parts[0];
        var firstLength = StringInfo.GetNextTextElementLength(single);
        return single.Length > firstLength
            ? FirstElement(single) + FirstElement(single[firstLength..])
            : FirstElement(single);
    }

    public static string PlayPauseGlyph(bool isPlaying)
        => isPlaying ? "\uE769" : "\uE768";

    public static string PlayPauseLabel(bool isPlaying)
        => isPlaying ? Loc.Get("Player_Pause") : Loc.Get("Player_Resume");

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
        RepeatMode.All => Loc.Get("Player_RepeatAll"),
        RepeatMode.One => Loc.Get("Player_RepeatOne"),
        _ => Loc.Get("Player_RepeatOff")
    };

    public static string LikeGlyph(bool isLiked)
        => isLiked ? "\uEB52" : "\uEB51";

    public static string LikeToolTip(bool isLiked)
        => isLiked ? Loc.Get("Player_Unlike") : Loc.Get("Player_Like");

    public static string ShuffleToolTip(bool isShuffleEnabled)
        => isShuffleEnabled ? Loc.Get("Player_ShuffleOn") : Loc.Get("Player_ShuffleOff");

    /// <summary>For TrackRowControl.ActionLabel, a custom property that x:Uid isn't known to set.</summary>
    public static string AddToPlaylistLabel => Loc.Get("Playlist_Add");
}
