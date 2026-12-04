using Boombox.Core.Models;

namespace Boombox.Integration;

/// <summary>Text shaping for Win32 shell surfaces (tray tooltip, tray menu header, thumbnail toolbar tips).</summary>
public static class ShellTextFormat
{
    /// <summary>NOTIFYICONDATAW.szTip holds 128 WCHARs including the terminator.</summary>
    public const int TrayTooltipMaxChars = 127;

    /// <summary>Win32 menu items render more than this poorly; keep the header readable.</summary>
    public const int MenuHeaderMaxChars = 60;

    public static string BuildTrayTooltip(Track? track, bool isPlaying)
    {
        if (track is null)
        {
            return "Boombox Deck";
        }

        var artist = JoinArtists(track);
        var line = string.IsNullOrWhiteSpace(artist) ? track.Title : $"{track.Title} — {artist}";
        var prefix = isPlaying ? "▶ " : "⏸ ";
        return Truncate($"Boombox Deck\n{prefix}{line}", TrayTooltipMaxChars);
    }

    /// <param name="emptyText">Localized "nothing playing" text (kept as a parameter so this stays resource-free and testable).</param>
    public static string BuildMenuHeader(Track? track, string emptyText)
    {
        if (track is null)
        {
            return EscapeMenuText(emptyText);
        }

        var artist = JoinArtists(track);
        var line = string.IsNullOrWhiteSpace(artist) ? track.Title : $"{track.Title} — {artist}";
        return EscapeMenuText(Truncate(line, MenuHeaderMaxChars));
    }

    /// <summary>Win32 menus treat '&amp;' as a mnemonic marker; double it to show a literal ampersand.</summary>
    public static string EscapeMenuText(string text) => text.Replace("&", "&&", StringComparison.Ordinal);

    public static string Truncate(string text, int maxChars)
    {
        if (maxChars <= 1 || text.Length <= maxChars)
        {
            return text;
        }

        var cut = maxChars - 1;
        // Never split a UTF-16 surrogate pair.
        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return string.Concat(text.AsSpan(0, cut), "…");
    }

    private static string JoinArtists(Track track)
        => string.Join(", ", track.Artists.Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)));
}
