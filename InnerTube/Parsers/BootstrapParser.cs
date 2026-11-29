using System.Text.Json;

namespace Boombox.InnerTube.Parsers;

/// <summary>
/// Reads visitorData / clientVersion from <c>music.youtube.com/sw.js_data</c>, a positional JSON
/// array whose layout has shifted over time. Known positions are tried first, then a bounded scan.
/// </summary>
public static class BootstrapParser
{
    private const int MaxScanDepth = 8;

    public static string StripXssiPrefix(string text)
    {
        if (!text.StartsWith(")]}'", StringComparison.Ordinal))
        {
            return text;
        }

        var nl = text.IndexOf('\n');
        return nl >= 0 ? text[(nl + 1)..] : text[4..];
    }

    public static bool TryExtract(JsonElement root, out string? visitorData, out string? clientVersion)
    {
        // Current layout: the config array sits one level deeper than it used to.
        visitorData = StringAt(root, 0, 2, 0, 0, 13)
            ?? StringAt(root, 0, 2, 6)
            ?? StringAt(root, 0, 2, 0, 13);
        clientVersion = StringAt(root, 0, 2, 0, 0, 16);

        if (!IsVisitorData(visitorData))
        {
            visitorData = FindVisitorData(root, depth: 0);
        }

        if (clientVersion is not null && !LooksLikeClientVersion(clientVersion))
        {
            clientVersion = null;
        }

        return visitorData is not null;
    }

    private static string? StringAt(JsonElement element, params ReadOnlySpan<int> path)
    {
        var current = element;
        foreach (var index in path)
        {
            if (current.ValueKind != JsonValueKind.Array || current.GetArrayLength() <= index)
            {
                return null;
            }

            current = current[index];
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    // visitorData is a base64url protobuf that starts with "Cg" (field 1, length-delimited).
    private static bool IsVisitorData(string? value)
        => value is { Length: >= 16 } && value.StartsWith("Cg", StringComparison.Ordinal) && !value.Contains(' ');

    private static bool LooksLikeClientVersion(string value)
        => value.StartsWith("1.", StringComparison.Ordinal) && value.Count(static c => c == '.') >= 2;

    private static string? FindVisitorData(JsonElement element, int depth)
    {
        if (depth > MaxScanDepth)
        {
            return null;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                return IsVisitorData(value) ? value : null;

            case JsonValueKind.Array:
                foreach (var child in element.EnumerateArray())
                {
                    if (FindVisitorData(child, depth + 1) is { } found)
                    {
                        return found;
                    }
                }

                return null;

            default:
                return null;
        }
    }
}
