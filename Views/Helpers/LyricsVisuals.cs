namespace Boombox.Views.Helpers;

/// <summary>x:Bind functions for lyric line visuals (kept out of the view model: these are presentation values).</summary>
public static class LyricsVisuals
{
    /// <summary>The sung line at full strength; the rest dimmed but readable.</summary>
    public static double LineOpacity(bool isActive) => isActive ? 1.0 : 0.45;
}
