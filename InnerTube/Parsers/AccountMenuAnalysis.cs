using System.Text.Json;

namespace Boombox.InnerTube.Parsers;

/// <summary>What <c>account/account_menu</c> says about the signed-in account.</summary>
/// <param name="HasAccount">The menu names an account; false for a guest menu or an unknown layout.</param>
/// <param name="HasUpgradeLink">The menu links to the page that sells Premium.</param>
public readonly record struct AccountMenuAnalysis(
    bool HasAccount,
    bool HasUpgradeLink,
    string? AccountName,
    string? AvatarUrl)
{
    private const string UpgradeBrowseId = "SPunlimited";

    public static AccountMenuAnalysis Parse(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            string? accountName = null;
            string? avatarUrl = null;
            FindAccountHeader(doc.RootElement, ref accountName, ref avatarUrl);
            return new AccountMenuAnalysis(
                !string.IsNullOrEmpty(accountName) || !string.IsNullOrEmpty(avatarUrl),
                HasBrowseId(doc.RootElement, UpgradeBrowseId),
                accountName,
                avatarUrl);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return default;
        }
    }

    private static bool HasBrowseId(JsonElement element, string browseId) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(p =>
            (p.NameEquals("browseId") && p.Value.ValueKind == JsonValueKind.String && p.Value.ValueEquals(browseId)) ||
            HasBrowseId(p.Value, browseId)),
        JsonValueKind.Array => element.EnumerateArray().Any(item => HasBrowseId(item, browseId)),
        _ => false,
    };

    private static void FindAccountHeader(JsonElement element, ref string? accountName, ref string? avatarUrl)
    {
        if (accountName is not null && avatarUrl is not null)
        {
            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("activeAccountHeaderRenderer", out var header) &&
                header.ValueKind == JsonValueKind.Object)
            {
                if (header.TryGetProperty("accountName", out var nameObj))
                {
                    accountName = ReadSimpleOrRunsText(nameObj);
                }

                if (header.TryGetProperty("accountPhoto", out var photo) &&
                    photo.TryGetProperty("thumbnails", out var thumbs) &&
                    thumbs.ValueKind == JsonValueKind.Array &&
                    thumbs.GetArrayLength() > 0 &&
                    thumbs[0].TryGetProperty("url", out var urlProp))
                {
                    avatarUrl = urlProp.GetString();
                    if (avatarUrl?.StartsWith("//", StringComparison.Ordinal) == true)
                    {
                        avatarUrl = "https:" + avatarUrl;
                    }
                }

                return;
            }

            foreach (var prop in element.EnumerateObject())
            {
                FindAccountHeader(prop.Value, ref accountName, ref avatarUrl);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                FindAccountHeader(item, ref accountName, ref avatarUrl);
            }
        }
    }

    private static string? ReadSimpleOrRunsText(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (obj.TryGetProperty("simpleText", out var simple) && simple.ValueKind == JsonValueKind.String)
        {
            return simple.GetString();
        }

        if (obj.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var run in runs.EnumerateArray())
            {
                if (run.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    parts.Add(t.GetString()!);
                }
            }

            return parts.Count > 0 ? string.Concat(parts) : null;
        }

        return null;
    }
}
