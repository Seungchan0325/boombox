namespace Boombox.Controls;

/// <summary>
/// What the player bar leaves out as it gets narrower, least important first. Each step includes
/// the ones before it; the hidden controls move to the "more" menu.
/// </summary>
public enum PlayerBarStep
{
    Full,
    NoMiniPlayer,
    NoTimeText,
    TightSpacing,
    NoOutputDevice,
    NoDislike,
    NoShuffleAndRepeat,
    NoLyrics,
    NoQueue,
    NoLike
}

/// <summary>
/// Chooses the player bar's layout from its width. The sizes match PlayerBarControl.xaml and the
/// button styles it uses; update both together.
/// </summary>
public static class PlayerBarLayout
{
    /// <summary>The title gets at least this much.</summary>
    private const double MinTitleWidth = 100;

    // Once something is hidden, the title gets this much before any room is used to center the
    // transport controls.
    private const double ComfortableTitleWidth = 160;

    private const double HorizontalPadding = 16 + 12;
    private const double ButtonWidth = 32;
    private const double PlayButtonWidth = 40;

    // The artwork, the gap on both sides of the title, and the margin before the buttons after it.
    private const double ArtworkAndTitleGaps = 52 + 12 + 12 + 2;
    private const double PanelSpacing = 4;

    // "1:23:45 / 1:23:45" at the normal text size without its gaps, then the gaps in and after it.
    private const double LongTimeText = 83;
    private const double TimeTextGaps = 4 + 4 + 8 + PanelSpacing;

    // The data saver button after the time (shown only while data saver is on, hidden with the time), and its gap.
    private const double DataSaverIndicator = ButtonWidth + 4;

    /// <param name="width">Inside the dock's border.</param>
    /// <param name="textScale">The Windows text size setting (1 to 2.25): the time grows with it.</param>
    /// <param name="dataSaver">The data saver indicator is shown; it sits with the time and hides with it.</param>
    public static PlayerBarStep GetStep(double width, double textScale, bool dataSaver = false)
    {
        var step = PlayerBarStep.Full;
        while (step < PlayerBarStep.NoLike && width < GetRequiredWidth(step, textScale, dataSaver))
        {
            step++;
        }

        return step;
    }

    /// <summary>The narrowest width that fits everything the step shows, with a readable title.</summary>
    public static double GetRequiredWidth(PlayerBarStep step, double textScale, bool dataSaver = false)
        => GetFixedWidth(step) + GetTrackWidth(step, MinTitleWidth) + GetPanelWidth(step, textScale, dataSaver);

    /// <summary>
    /// The least width of the right-hand column, which also grows to fit its content. It's normally
    /// as wide as the left one, to center the transport controls, but less if the title needs the room.
    /// </summary>
    public static double GetRightColumnMinWidth(double width, PlayerBarStep step)
    {
        var available = width - GetFixedWidth(step);
        var centered = available / 2;
        return Math.Max(0, step == PlayerBarStep.Full
            ? centered
            : Math.Min(centered, available - GetTrackWidth(step, ComfortableTitleWidth)));
    }

    public static double GetColumnSpacing(PlayerBarStep step) => IsTight(step) ? 8 : 20;

    public static double GetTransportSpacing(PlayerBarStep step) => IsTight(step) ? 2 : 12;

    /// <summary>Between the buttons after the title.</summary>
    public static double GetTrackButtonSpacing(PlayerBarStep step) => IsTight(step) ? 4 : 12;

    private static bool IsTight(PlayerBarStep step) => step >= PlayerBarStep.TightSpacing;

    /// <summary>The transport controls, and the space around the three groups.</summary>
    private static double GetFixedWidth(PlayerBarStep step)
    {
        var buttons = step >= PlayerBarStep.NoShuffleAndRepeat ? 2 : 4;
        return HorizontalPadding + (2 * GetColumnSpacing(step)) +
            PlayButtonWidth + (buttons * (ButtonWidth + GetTransportSpacing(step)));
    }

    private static double GetTrackWidth(PlayerBarStep step, double titleWidth)
    {
        // Like, dislike and the menu.
        var buttons = 3;
        buttons -= step >= PlayerBarStep.NoDislike ? 1 : 0;
        buttons -= step >= PlayerBarStep.NoLike ? 1 : 0;
        return ArtworkAndTitleGaps + titleWidth + GetRowWidth(buttons, GetTrackButtonSpacing(step));
    }

    private static double GetPanelWidth(PlayerBarStep step, double textScale, bool dataSaver)
    {
        // Lyrics, queue, output device, volume, mini player and now playing.
        var buttons = 6;
        buttons -= step >= PlayerBarStep.NoMiniPlayer ? 1 : 0;
        buttons -= step >= PlayerBarStep.NoOutputDevice ? 1 : 0;
        buttons -= step >= PlayerBarStep.NoLyrics ? 1 : 0;
        buttons -= step >= PlayerBarStep.NoQueue ? 1 : 0;
        var time = step >= PlayerBarStep.NoTimeText
            ? 0
            : TimeTextGaps + (LongTimeText * textScale) + (dataSaver ? DataSaverIndicator : 0);
        return time + GetRowWidth(buttons, PanelSpacing);
    }

    private static double GetRowWidth(int buttons, double spacing)
        => (buttons * ButtonWidth) + ((buttons - 1) * spacing);
}
