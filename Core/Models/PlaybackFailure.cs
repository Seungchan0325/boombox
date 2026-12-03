namespace Boombox.Core.Models;

/// <summary>Why a track couldn't be played. Decides the message, the retry and what the queue does next.</summary>
public enum PlaybackFailureKind
{
    /// <summary>Nothing more specific is known; the message carries the raw detail.</summary>
    Unknown,

    /// <summary>Age-restricted and the account's age isn't confirmed (or nobody is signed in).</summary>
    AgeRestricted,

    /// <summary>YouTube wants a sign-in for another reason than age (session expired, …).</summary>
    SignInRequired,

    /// <summary>"Sign in to confirm you're not a bot": YouTube throttles this client, not the track.</summary>
    BotCheck,

    Private,

    /// <summary>Removed, deleted or otherwise gone from YouTube.</summary>
    Removed,

    /// <summary>UNPLAYABLE without a reason we recognize.</summary>
    Unplayable,

    RegionBlocked,
    PremiumOnly,
    MembersOnly,
    LiveOrUpcoming,

    /// <summary>The response had no audio format this app can play.</summary>
    NoAudioFormat,

    /// <summary>The audio URL was refused (403/410) even after a refresh, or YouTube sent a SABR-only stream.</summary>
    StreamRejected,

    Network,
    Timeout,

    /// <summary>The player script couldn't be loaded, parsed or run (signature / n parameter).</summary>
    PlayerScript,

    /// <summary>Media Foundation couldn't open or decode the audio.</summary>
    Decoder,

    NoAudioOutput,
}

/// <summary>A failed play, as the engine reports it (<see cref="Message"/> is what the player shows).</summary>
public sealed record PlaybackFailure(Track Track, PlaybackFailureKind Kind, string Message, string? Detail);

/// <summary>
/// A play request failed for a known reason. Thrown by the resolver with a technical message; the engine
/// rethrows it to callers with the user-facing message. <see cref="Detail"/> keeps what YouTube or the
/// system said (YouTube's localized reason, when it gave one).
/// Derives from <see cref="InvalidOperationException"/> so existing "retry with a fresh token" handling sees it.
/// </summary>
public sealed class PlaybackFailureException : InvalidOperationException
{
    public PlaybackFailureException(PlaybackFailureKind kind, string message, string? detail = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Detail = detail;
    }

    public PlaybackFailureKind Kind { get; }

    public string? Detail { get; }
}

/// <summary>The parts of an InnerTube <c>playabilityStatus</c> that say why a video can't be played.</summary>
/// <param name="Status">e.g. LOGIN_REQUIRED, UNPLAYABLE, ERROR, AGE_VERIFICATION_REQUIRED.</param>
/// <param name="Reason">YouTube's localized reason (the request's <c>hl</c>).</param>
/// <param name="Subreason">The error screen's sub-reason, if any.</param>
/// <param name="HasAgeGate">
/// <c>desktopLegacyAgeGateReason</c> is present: YouTube's own, language-independent mark of an age gate.
/// </param>
/// <param name="ErrorCode">e.g. PLAYABILITY_ERROR_CODE_EMBEDDER_IDENTITY_DENIED.</param>
/// <param name="IsLive">videoDetails says the video is a live stream right now.</param>
public sealed record PlayabilityInfo(
    string? Status,
    string? Reason,
    string? Subreason = null,
    bool HasAgeGate = false,
    string? ErrorCode = null,
    bool IsLive = false)
{
    public string Describe()
        => string.Join(" / ", new[] { Status, Reason, Subreason, ErrorCode, HasAgeGate ? "age-gate" : null }
            .Where(static s => !string.IsNullOrWhiteSpace(s)));
}
