using System.Text.Json;
using Boombox.InnerTube.Parsing;

namespace Boombox.InnerTube.Parsers;

public static class FeedbackParser
{
    /// <summary>
    /// /feedback answers HTTP 200 even when it ignores a token; feedbackResponses[].isProcessed
    /// says whether each one was applied. True only if all of them were.
    /// </summary>
    public static bool AllProcessed(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return false;
        }

        using var doc = JsonDocument.Parse(rawJson);
        return doc.RootElement.TryNavigate(out var responses, "feedbackResponses") &&
               responses.ValueKind == JsonValueKind.Array &&
               responses.GetArrayLength() > 0 &&
               responses.EnumerateArray().All(static r => r.GetBoolOrNull("isProcessed") == true);
    }
}
