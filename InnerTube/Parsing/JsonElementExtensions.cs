using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Boombox.InnerTube.Parsing;

public static class JsonElementExtensions
{
    public static bool TryNavigate(this JsonElement root, out JsonElement value, params ReadOnlySpan<string> path)
    {
        var current = root;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                value = default;
                return false;
            }
        }

        value = current;
        return true;
    }

    public static string? GetStringOrNull(this JsonElement element, string propertyName)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(propertyName, out var prop)
           && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    public static long? GetInt64OrNull(this JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static int? GetInt32OrNull(this JsonElement element, string propertyName)
    {
        var value = element.GetInt64OrNull(propertyName);
        return value is >= int.MinValue and <= int.MaxValue ? (int)value.Value : null;
    }

    public static double? GetDoubleOrNull(this JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static string? GetRunsText(this JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (element.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var run in runs.EnumerateArray())
            {
                if (run.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    sb.Append(t.GetString());
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }

        return element.GetStringOrNull("simpleText");
    }

    public static string? ExtractBestThumbnailUrl(this JsonElement thumbnailContainer)
    {
        if (thumbnailContainer.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        JsonElement thumbs;
        if (thumbnailContainer.TryGetProperty("thumbnails", out var direct) && direct.ValueKind == JsonValueKind.Array)
        {
            thumbs = direct;
        }
        else if (thumbnailContainer.TryNavigate(out var nested, "musicThumbnailRenderer", "thumbnail", "thumbnails") &&
                 nested.ValueKind == JsonValueKind.Array)
        {
            thumbs = nested;
        }
        else
        {
            return null;
        }

        string? bestUrl = null;
        var bestWidth = -1;
        foreach (var item in thumbs.EnumerateArray())
        {
            var url = item.GetStringOrNull("url");
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            var width = item.GetInt32OrNull("width") ?? 0;
            if (width >= bestWidth)
            {
                bestWidth = width;
                bestUrl = url;
            }
        }

        return bestUrl;
    }

    public static TimeSpan ParseDurationText(string? durationText)
    {
        if (string.IsNullOrWhiteSpace(durationText))
        {
            return TimeSpan.Zero;
        }

        var parts = durationText.Trim().Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
        {
            return new TimeSpan(0, m, s);
        }

        if (parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mm) &&
            int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ss))
        {
            return new TimeSpan(h, mm, ss);
        }

        return TimeSpan.Zero;
    }
}
