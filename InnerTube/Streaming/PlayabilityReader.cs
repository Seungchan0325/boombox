using System.Text.Json;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsing;
using Boombox.Playback;

namespace Boombox.InnerTube.Streaming;

/// <summary>Reads why a <c>/player</c> response can't be played.</summary>
public static class PlayabilityReader
{
    /// <summary>
    /// The playability of a <c>/player</c> response, or null when it is playable: <c>playabilityStatus</c>
    /// is OK (or missing) and the video isn't a live stream (whose formats are segments, not a song file).
    /// </summary>
    public static PlayabilityInfo? Read(JsonElement root)
    {
        var isLive = root.TryNavigate(out var live, "videoDetails", "isLive") && live.ValueKind == JsonValueKind.True;
        if (!root.TryGetProperty("playabilityStatus", out var playability) || playability.ValueKind != JsonValueKind.Object)
        {
            return isLive ? new PlayabilityInfo("OK", null, IsLive: true) : null;
        }

        var status = playability.GetStringOrNull("status");
        if (string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase) && !isLive)
        {
            return null;
        }

        string? subreason = null;
        if (playability.TryNavigate(out var subreasonElement, "errorScreen", "playerErrorMessageRenderer", "subreason"))
        {
            subreason = subreasonElement.GetStringOrNull("simpleText") ?? JoinRuns(subreasonElement);
        }

        return new PlayabilityInfo(
            Status: status,
            Reason: playability.GetStringOrNull("reason"),
            Subreason: subreason,
            HasAgeGate: playability.TryGetProperty("desktopLegacyAgeGateReason", out _),
            ErrorCode: playability.GetStringOrNull("errorCode"),
            IsLive: isLive);
    }

    /// <summary>Throws a classified <see cref="PlaybackFailureException"/> when the response can't be played.</summary>
    public static void ThrowIfNotPlayable(JsonElement root, string videoId)
    {
        if (Read(root) is not { } info)
        {
            return;
        }

        throw new PlaybackFailureException(
            PlaybackFailurePolicy.ClassifyPlayability(info),
            $"Track '{videoId}' is not playable: {info.Describe()}",
            // Only a reason YouTube gave reaches the message (localized by hl), never the status code.
            info.Reason);
    }

    private static string? JoinRuns(JsonElement text)
    {
        if (!text.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var joined = string.Concat(runs.EnumerateArray().Select(static r => r.GetStringOrNull("text")));
        return joined.Length > 0 ? joined : null;
    }
}
