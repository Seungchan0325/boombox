using System.Text;

namespace Boombox.Views.Helpers;

/// <summary>How synced lyrics look and move (kept out of the view model: these are presentation values).</summary>
public static class LyricsVisuals
{
    public const double ActiveScale = 1.0;
    public const double InactiveScale = 0.94;

    private const double StaggerSeconds = 0.045;
    private const double MaxStaggerSeconds = 0.4;

    // A jump further than this is a seek, where a ripple through the lines would look slow.
    private const int MaxStaggeredJump = 2;

    /// <summary>The sung line is at full strength; the others fade with their distance from it.</summary>
    /// <param name="distance">Lines away from the sung one (0 = sung, negative = already sung).</param>
    /// <param name="isBrowsing">The user is scrolling, so every line has to be readable.</param>
    public static double LineOpacity(int distance, bool isBrowsing, bool isHighContrast)
    {
        if (distance == 0 || isHighContrast)
        {
            return 1.0;
        }

        if (isBrowsing)
        {
            return 0.62;
        }

        // Sung lines fade faster than the ones still to come.
        return distance > 0
            ? Math.Max(0.16, 0.5 - ((distance - 1) * 0.075))
            : Math.Max(0.1, 0.34 + ((distance + 1) * 0.1));
    }

    /// <summary>
    /// Seconds a line waits before it starts moving. Going forward, the lines follow each other
    /// from the top down; everything moves at once after a seek or when going back.
    /// </summary>
    public static double StaggerDelay(int index, int fromIndex, int toIndex)
    {
        var isNextLine = toIndex > fromIndex && toIndex - fromIndex <= MaxStaggeredJump;
        return isNextLine ? Math.Clamp((index - toIndex + 1) * StaggerSeconds, 0, MaxStaggerSeconds) : 0;
    }

    /// <summary>
    /// Korean text may wrap between any two syllables, which splits words. An invisible word joiner
    /// between them makes lines wrap at spaces; a word wider than the line can still be broken.
    /// </summary>
    public static string KeepWordsTogether(string text)
    {
        const char WordJoiner = '\u2060';
        var result = new StringBuilder(text.Length * 2);
        for (var i = 0; i < text.Length; i++)
        {
            if (i > 0 && !char.IsWhiteSpace(text[i]) && !char.IsWhiteSpace(text[i - 1]) &&
                (IsHangul(text[i]) || IsHangul(text[i - 1])))
            {
                result.Append(WordJoiner);
            }

            result.Append(text[i]);
        }

        return result.ToString();

        static bool IsHangul(char c) => c is >= '\uAC00' and <= '\uD7A3';
    }

    /// <summary>
    /// How visible something small is near the top or bottom: gone by the time the edge cuts into it.
    /// </summary>
    public static double EdgeFade(double top, double bottom, double viewportHeight, double fadeHeight)
    {
        if (fadeHeight <= 0 || viewportHeight <= 0)
        {
            return 1.0;
        }

        // Faded out by the time the edge cuts into it.
        var room = Math.Min(top, viewportHeight - bottom);
        var t = Math.Clamp(room / fadeHeight, 0, 1);
        return t * t * (3 - (2 * t));
    }

    /// <summary>Brightness of one of the three dots that fill up during an instrumental break.</summary>
    public static double BreakDotOpacity(int dot, double progress)
        => 0.28 + (0.72 * Math.Clamp((progress * 3) - dot, 0, 1));
}
