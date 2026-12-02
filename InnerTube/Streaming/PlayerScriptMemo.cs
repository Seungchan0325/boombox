namespace Boombox.InnerTube.Streaming;

/// <summary>
/// The last player script the app found (hash and URL), kept next to the cached scripts so the next
/// start can use it before asking YouTube which script is current.
/// </summary>
internal static class PlayerScriptMemo
{
    public const string FileName = "current.txt";

    public sealed record Entry(string Hash, string Url);

    /// <summary>The remembered script, if the file is valid and its script is still cached.</summary>
    public static Entry? Read(string scriptsDir)
    {
        try
        {
            var lines = File.ReadAllLines(Path.Combine(scriptsDir, FileName));
            if (lines.Length < 2 || !IsValidHash(lines[0]) || !Uri.TryCreate(lines[1], UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps)
            {
                return null;
            }

            return File.Exists(ScriptPath(scriptsDir, lines[0])) ? new Entry(lines[0], lines[1]) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Write(string scriptsDir, Entry entry)
    {
        if (!IsValidHash(entry.Hash))
        {
            return;
        }

        try
        {
            var path = Path.Combine(scriptsDir, FileName);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllLines(temp, [entry.Hash, entry.Url]);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only an optimisation: without it the next start asks YouTube first.
        }
    }

    public static string ScriptPath(string scriptsDir, string hash) => Path.Combine(scriptsDir, $"player_{hash}.js");

    /// <summary>
    /// Whether a cached or downloaded file can be the player script: big enough and carrying the
    /// signature timestamp. A truncated file or an HTML error page (e.g. from a captive portal)
    /// fails this and is downloaded again instead of breaking playback until the next script.
    /// </summary>
    public static bool IsUsableScript(string source)
        => source.Length >= 100_000 && source.Contains("signatureTimestamp", StringComparison.Ordinal);

    // The hash becomes part of a file name.
    private static bool IsValidHash(string hash)
        => hash.Length is > 0 and <= 80 && hash.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
