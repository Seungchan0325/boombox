using System.Globalization;
using System.Text.RegularExpressions;

namespace Boombox.Core;

/// <summary>
/// Asks Google's image CDN for a different size (01-innertube-api.md: <c>=w544-h544-l90-rj</c> for the
/// full-screen view). Other hosts (i.ytimg.com video thumbnails) are returned unchanged.
/// </summary>
public static partial class ArtworkUrl
{
    [GeneratedRegex(@"=w\d+-h\d+")]
    private static partial Regex WidthHeight();

    [GeneratedRegex(@"=s\d+")]
    private static partial Regex Square();

    public static string? ForSize(string? url, int pixels)
    {
        if (string.IsNullOrWhiteSpace(url) || pixels <= 0 ||
            !(url.Contains("googleusercontent.com", StringComparison.OrdinalIgnoreCase) ||
              url.Contains("ggpht.com", StringComparison.OrdinalIgnoreCase)))
        {
            return url;
        }

        var size = pixels.ToString(CultureInfo.InvariantCulture);
        if (WidthHeight().IsMatch(url))
        {
            return WidthHeight().Replace(url, $"=w{size}-h{size}", 1);
        }

        return Square().IsMatch(url) ? Square().Replace(url, $"=s{size}", 1) : url;
    }
}
