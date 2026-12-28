using System.Net;
using System.Net.Sockets;
using Boombox.Core;
using Boombox.Core.Models;

namespace Boombox.Playback;

/// <summary>What the queue does after a track failed to play.</summary>
public enum PlaybackFailureAction
{
    /// <summary>Stay on the failed track and show why; Play tries it again.</summary>
    Stop,

    /// <summary>Show why and move on to the next track.</summary>
    SkipToNext,
}

/// <summary>
/// Turns a failed play into a failure class, a message and a decision (retry, skip or stop).
/// No UI or Media Foundation types, so every rule is unit-tested.
/// </summary>
public static class PlaybackFailurePolicy
{
    /// <summary>After this many tracks skipped in a row, stop instead of running through the whole queue.</summary>
    public const int MaxConsecutiveSkips = 5;

    // Reasons arrive in the request's language (hl = en or ko). desktopLegacyAgeGateReason and the
    // status codes come first; these words only refine what the status alone can't tell apart.
    // Korean words are escaped (code has no Hangul literals): 성인, 연령, 부적절.
    private static readonly string[] AgeWords = ["confirm your age", "age-restricted", "age restricted", "inappropriate for some users", "성인", "연령", "부적절"];

    // 봇
    private static readonly string[] BotWords = ["not a bot", "봇"];

    // 비공개
    private static readonly string[] PrivateWords = ["private video", "video is private", "비공개"];

    // 멤버
    private static readonly string[] MembersWords = ["members-only", "members only", "join this channel", "멤버"];

    // 프리미엄, 구매
    private static readonly string[] PremiumWords = ["premium", "purchase", "payment", "rent this", "프리미엄", "구매"];

    // 국가
    private static readonly string[] RegionWords = ["your country", "in your region", "국가"];

    // 삭제
    private static readonly string[] RemovedWords = ["removed", "deleted", "terminated", "no longer available", "삭제"];

    public static PlaybackFailureKind ClassifyPlayability(PlayabilityInfo info)
    {
        var status = info.Status?.Trim().ToUpperInvariant() ?? string.Empty;
        var text = $"{info.Reason} {info.Subreason}".ToLowerInvariant();

        if (status is "AGE_VERIFICATION_REQUIRED" or "AGE_CHECK_REQUIRED" || info.HasAgeGate)
        {
            return PlaybackFailureKind.AgeRestricted;
        }

        if (status == "LIVE_STREAM_OFFLINE" || (status == "OK" && info.IsLive))
        {
            return PlaybackFailureKind.LiveOrUpcoming;
        }

        if (ContainsAny(text, BotWords))
        {
            return PlaybackFailureKind.BotCheck;
        }

        if (ContainsAny(text, AgeWords))
        {
            return PlaybackFailureKind.AgeRestricted;
        }

        if (ContainsAny(text, PrivateWords))
        {
            return PlaybackFailureKind.Private;
        }

        if (ContainsAny(text, MembersWords))
        {
            return PlaybackFailureKind.MembersOnly;
        }

        if (ContainsAny(text, PremiumWords))
        {
            return PlaybackFailureKind.PremiumOnly;
        }

        if (ContainsAny(text, RegionWords))
        {
            return PlaybackFailureKind.RegionBlocked;
        }

        if (ContainsAny(text, RemovedWords))
        {
            return PlaybackFailureKind.Removed;
        }

        return status switch
        {
            "LOGIN_REQUIRED" => PlaybackFailureKind.SignInRequired,
            "ERROR" => PlaybackFailureKind.Removed,
            "UNPLAYABLE" or "CONTENT_CHECK_REQUIRED" => PlaybackFailureKind.Unplayable,
            _ => PlaybackFailureKind.Unknown,
        };
    }

    /// <summary>The failure class of an exception from opening a track.</summary>
    /// <param name="callerCancelled">The caller (or a newer track) cancelled: not a failure at all.</param>
    public static PlaybackFailureKind Classify(Exception exception, bool callerCancelled = false)
    {
        switch (exception)
        {
            case PlaybackFailureException known:
                return known.Kind;
            case TimeoutException:
                return PlaybackFailureKind.Timeout;
            case OperationCanceledException when !callerCancelled:
                // HttpClient.Timeout surfaces as a TaskCanceledException nobody asked for.
                return PlaybackFailureKind.Timeout;
            case HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }:
                return PlaybackFailureKind.SignInRequired;
            case HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Gone }:
                return PlaybackFailureKind.StreamRejected;
            case HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }:
                return PlaybackFailureKind.BotCheck;
            case HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout }:
                return PlaybackFailureKind.Timeout;
            case HttpRequestException:
            case SocketException:
            case IOException when exception.InnerException is SocketException:
                return PlaybackFailureKind.Network;
        }

        return exception.InnerException is { } inner && !ReferenceEquals(inner, exception)
            ? Classify(inner, callerCancelled)
            : PlaybackFailureKind.Unknown;
    }

    /// <summary>
    /// Whether the open should be retried once with a refreshed player script and PO token.
    /// Not for failures that belong to the track or the account: a token can't fix those, and minting one
    /// takes up to 25 s of an unexplained spinner.
    /// </summary>
    public static bool CanRetryWithFreshToken(PlaybackFailureKind kind) => kind is
        PlaybackFailureKind.Unknown or
        PlaybackFailureKind.Unplayable or
        PlaybackFailureKind.BotCheck or
        PlaybackFailureKind.NoAudioFormat or
        PlaybackFailureKind.StreamRejected or
        PlaybackFailureKind.PlayerScript;

    /// <summary>The failure is about this track; the next one may well play.</summary>
    public static bool IsTrackSpecific(PlaybackFailureKind kind) => kind is
        PlaybackFailureKind.AgeRestricted or
        PlaybackFailureKind.Private or
        PlaybackFailureKind.Removed or
        PlaybackFailureKind.Unplayable or
        PlaybackFailureKind.RegionBlocked or
        PlaybackFailureKind.PremiumOnly or
        PlaybackFailureKind.MembersOnly or
        PlaybackFailureKind.LiveOrUpcoming or
        PlaybackFailureKind.NoAudioFormat or
        PlaybackFailureKind.Decoder;

    /// <summary>
    /// Skip only when the queue moved onto the track by itself (track ended, Next, a skip): a track the
    /// user picked stays, with the reason shown. Failures that would hit the next track as well (network,
    /// sign-in, no output device) stop, and so does a long run of skips.
    /// </summary>
    public static PlaybackFailureAction Decide(PlaybackFailureKind kind, bool reachedByAutoAdvance, bool hasNext, int consecutiveSkips)
        => reachedByAutoAdvance && hasNext && IsTrackSpecific(kind) && consecutiveSkips < MaxConsecutiveSkips
            ? PlaybackFailureAction.SkipToNext
            : PlaybackFailureAction.Stop;

    /// <summary>The message the player, banner and toast show.</summary>
    /// <param name="detail">What YouTube or the system said; shown only when nothing better is known.</param>
    public static string Describe(PlaybackFailureKind kind, string? detail) => kind switch
    {
        PlaybackFailureKind.AgeRestricted => Loc.Get("PlaybackFailure_AgeRestricted"),
        PlaybackFailureKind.SignInRequired => Loc.Get("PlaybackFailure_SignInRequired"),
        PlaybackFailureKind.BotCheck => Loc.Get("PlaybackFailure_BotCheck"),
        PlaybackFailureKind.Private => Loc.Get("PlaybackFailure_Private"),
        PlaybackFailureKind.Removed => Loc.Get("PlaybackFailure_Removed"),
        PlaybackFailureKind.Unplayable => string.IsNullOrWhiteSpace(detail)
            ? Loc.Get("PlaybackFailure_Unplayable")
            : Loc.Format("PlaybackFailure_UnplayableFormat", detail),
        PlaybackFailureKind.RegionBlocked => Loc.Get("PlaybackFailure_RegionBlocked"),
        PlaybackFailureKind.PremiumOnly => Loc.Get("PlaybackFailure_PremiumOnly"),
        PlaybackFailureKind.MembersOnly => Loc.Get("PlaybackFailure_MembersOnly"),
        PlaybackFailureKind.LiveOrUpcoming => Loc.Get("PlaybackFailure_LiveOrUpcoming"),
        PlaybackFailureKind.NoAudioFormat => Loc.Get("PlaybackFailure_NoAudioFormat"),
        PlaybackFailureKind.StreamRejected => Loc.Get("PlaybackFailure_StreamRejected"),
        PlaybackFailureKind.Network => Loc.Get("PlaybackFailure_Network"),
        PlaybackFailureKind.Timeout => Loc.Get("PlaybackFailure_Timeout"),
        PlaybackFailureKind.PlayerScript => Loc.Get("PlaybackFailure_PlayerScript"),
        PlaybackFailureKind.Decoder => Loc.Get("PlaybackFailure_Decoder"),
        PlaybackFailureKind.NoAudioOutput => Loc.Get("Playback_NoAudioOutput"),
        _ => string.IsNullOrWhiteSpace(detail)
            ? Loc.Get("PlaybackFailure_Unknown")
            : Loc.Format("PlaybackFailure_UnknownFormat", detail),
    };

    /// <summary>The message for a failure the queue skips past.</summary>
    public static string DescribeSkipped(string message) => Loc.Format("PlaybackFailure_SkippedFormat", message);

    private static bool ContainsAny(string text, string[] words)
    {
        foreach (var word in words)
        {
            if (text.Contains(word, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
