using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Boombox.Core.Models;

namespace Boombox.InnerTube.Lyrics;

/// <summary>
/// Standard LRC parsing (01-innertube-api.md §2.3): <c>[mm:ss.xx]</c> and <c>[mm:ss.xxx]</c> stamps,
/// several stamps on one line (<c>[00:12.34][01:20.50] chorus</c>) expanded and sorted, metadata tags
/// skipped, an <c>[offset:±ms]</c> tag applied, and enhanced-LRC word stamps (<c>&lt;mm:ss.xx&gt;</c>) removed.
/// </summary>
public static partial class LrcParser
{
    [GeneratedRegex(@"^\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]")]
    private static partial Regex LeadingTimeTag();

    [GeneratedRegex(@"<\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?>")]
    private static partial Regex WordTimeTag();

    [GeneratedRegex(@"^\[offset:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase)]
    private static partial Regex OffsetTag();

    public static IReadOnlyList<SyncedLyricLine> Parse(string? lrc)
    {
        if (string.IsNullOrWhiteSpace(lrc))
        {
            return [];
        }

        var offset = TimeSpan.Zero;
        var stamped = new List<(TimeSpan Time, int Order, string Text)>();
        var order = 0;

        foreach (var rawLine in lrc.Split('\n'))
        {
            var line = rawLine.Trim().TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            var offsetMatch = OffsetTag().Match(line);
            if (offsetMatch.Success)
            {
                // Positive offset = lyrics appear sooner.
                offset = TimeSpan.FromMilliseconds(int.Parse(offsetMatch.Groups[1].Value, CultureInfo.InvariantCulture));
                continue;
            }

            var times = new List<TimeSpan>();
            var rest = line;
            Match match;
            while ((match = LeadingTimeTag().Match(rest)).Success)
            {
                times.Add(ParseStamp(match));
                rest = rest[match.Length..];
            }

            if (times.Count == 0)
            {
                // Metadata ([ar:], [ti:] …) or stray text.
                continue;
            }

            var text = WordTimeTag().Replace(rest, string.Empty).Trim();
            foreach (var time in times)
            {
                stamped.Add((time, order++, text));
            }
        }

        return stamped
            .Select(s => (Time: s.Time - offset, s.Order, s.Text))
            .Select(s => (Time: s.Time < TimeSpan.Zero ? TimeSpan.Zero : s.Time, s.Order, s.Text))
            .OrderBy(s => s.Time)
            .ThenBy(s => s.Order)
            .Select(s => new SyncedLyricLine(s.Time, s.Text))
            .ToArray();
    }

    /// <summary>Serializes lines back to LRC (centiseconds) for the cache.</summary>
    public static string ToLrc(IEnumerable<SyncedLyricLine> lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            var t = line.Timestamp;
            var minutes = (int)t.TotalMinutes;
            sb.Append('[')
              .Append(minutes.ToString("00", CultureInfo.InvariantCulture)).Append(':')
              .Append(t.Seconds.ToString("00", CultureInfo.InvariantCulture)).Append('.')
              .Append((t.Milliseconds / 10).ToString("00", CultureInfo.InvariantCulture)).Append(']')
              .Append(line.Text)
              .Append('\n');
        }

        return sb.ToString();
    }

    private static TimeSpan ParseStamp(Match match)
    {
        var minutes = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var seconds = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var fraction = match.Groups[3].Success ? match.Groups[3].Value : string.Empty;
        var millis = fraction.Length switch
        {
            1 => int.Parse(fraction, CultureInfo.InvariantCulture) * 100,
            2 => int.Parse(fraction, CultureInfo.InvariantCulture) * 10,
            3 => int.Parse(fraction, CultureInfo.InvariantCulture),
            _ => 0
        };

        return new TimeSpan(0, 0, minutes, seconds, millis);
    }
}

public static class LyricsTimeline
{
    /// <summary>The shortest instrumental break worth showing.</summary>
    public static readonly TimeSpan MinBreak = TimeSpan.FromSeconds(4);

    /// <summary>Adds a break (a blank line) at the start if the song has a long intro.</summary>
    public static IReadOnlyList<SyncedLyricLine> WithIntroBreak(IReadOnlyList<SyncedLyricLine> lines)
        => lines.Count > 0 && lines[0].Timestamp >= MinBreak
            ? (SyncedLyricLine[])[new SyncedLyricLine(TimeSpan.Zero, string.Empty), .. lines]
            : lines;

    /// <summary>Index of the line being sung at <paramref name="position"/>; -1 before the first line.</summary>
    public static int FindActiveLineIndex(IReadOnlyList<SyncedLyricLine> lines, TimeSpan position)
    {
        int lo = 0, hi = lines.Count - 1, found = -1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (lines[mid].Timestamp <= position)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return found;
    }
}
