using System.Text.RegularExpressions;

namespace Boombox.InnerTube.Parsers;

/// <summary>
/// Tells whether InnerTube answered as signed out. An ended session gets HTTP 200 with the guest
/// version of the response, marked only by <c>logged_in = 0</c> in <c>serviceTrackingParams</c>.
/// </summary>
public static partial class SignedOutResponse
{
    // Quotes inside JSON strings are escaped, so titles and other text can't match.
    [GeneratedRegex("""
        "key"\s*:\s*"logged_in"\s*,\s*"value"\s*:\s*"0"|"loggedOut"\s*:\s*true
        """, RegexOptions.CultureInvariant)]
    private static partial Regex SignedOutMark();

    public static bool IsSignedOut(string responseJson) => SignedOutMark().IsMatch(responseJson);
}
