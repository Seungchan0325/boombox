namespace Boombox.Integration;

/// <summary>A window rectangle in physical pixels (screen coordinates).</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

/// <summary>
/// Window rules that hold no UI types, so they're unit-testable: what X does, the main window's
/// minimum size, where the sign-in window opens, and which tray items apply.
/// </summary>
public static class WindowLifecyclePolicy
{
    /// <summary>
    /// Smallest main window, in DIPs. The sign-in screen (logo, two lines of text, the button) and
    /// the signed-in shell (minimal navigation pane, the narrowest player bar) both fit.
    /// </summary>
    public const int MinWindowWidthDip = 480;
    public const int MinWindowHeightDip = 480;

    /// <summary>Half the sign-in screen's content column (360) plus a gap: the sign-in window keeps clear of it.</summary>
    public const int AuthPanelHalfWidthDip = 180 + 24;

    /// <summary>
    /// X hides the window to the tray only while signed in, with a tray icon and the setting on;
    /// there is nothing to keep running before sign-in, so signed out, X quits (and closes the
    /// sign-in window with it). Tray "완전 종료" always quits.
    /// </summary>
    public static bool ShouldHideToTrayOnClose(bool quitRequested, bool hasTrayIcon, bool isSignedIn, bool minimizeToTrayOnClose)
        => !quitRequested && hasTrayIcon && isSignedIn && minimizeToTrayOnClose;

    /// <summary>The mini player shows playback, so it's only offered while signed in (or to leave it).</summary>
    public static bool IsMiniPlayerItemEnabled(bool isMiniPlayer, bool isSignedIn)
        => isMiniPlayer || isSignedIn;

    /// <summary>Minimum main window size in physical pixels at <paramref name="scale"/> (DPI / 96).</summary>
    public static (int Width, int Height) GetMinimumWindowSize(double scale)
    {
        if (!(scale > 0))
        {
            scale = 1.0;
        }

        return ((int)Math.Ceiling(MinWindowWidthDip * scale), (int)Math.Ceiling(MinWindowHeightDip * scale));
    }

    /// <summary>
    /// Places the sign-in window beside the owner's centred content column (where the "sign in in
    /// the opened window / Cancel" panel is), so that panel stays visible: to its right if that fits
    /// in the work area, else to its left, else centred over the owner. Vertically centred on the
    /// owner. Always inside the work area; the size shrinks to fit it.
    /// </summary>
    public static PixelRect PlaceSignInWindow(PixelRect owner, int width, int height, PixelRect workArea, int panelHalfWidth)
    {
        width = Math.Max(1, Math.Min(width, workArea.Width));
        height = Math.Max(1, Math.Min(height, workArea.Height));

        var centerX = owner.X + (owner.Width / 2);
        int x;
        if (centerX + panelHalfWidth + width <= workArea.Right)
        {
            x = centerX + panelHalfWidth;
        }
        else if (centerX - panelHalfWidth - width >= workArea.X)
        {
            x = centerX - panelHalfWidth - width;
        }
        else
        {
            x = owner.X + ((owner.Width - width) / 2);
        }

        var y = owner.Y + ((owner.Height - height) / 2);
        x = Math.Clamp(x, workArea.X, workArea.Right - width);
        y = Math.Clamp(y, workArea.Y, workArea.Bottom - height);
        return new PixelRect(x, y, width, height);
    }
}
