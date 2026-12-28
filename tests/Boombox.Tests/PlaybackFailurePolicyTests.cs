using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Boombox.Core.Models;
using Boombox.InnerTube.Streaming;
using Boombox.Playback;
using Xunit;

namespace Boombox.Tests;

public sealed class PlaybackFailurePolicyTests
{
    // Shapes of real /player responses (WEB_REMIX, signed out, 2026-12-03), trimmed to playabilityStatus.
    private const string AgeGatedEn = """
        {"playabilityStatus":{"status":"LOGIN_REQUIRED","reason":"Sign in to confirm your age","desktopLegacyAgeGateReason":1,
         "errorScreen":{"playerErrorMessageRenderer":{"reason":{"runs":[{"text":"Sign in to confirm your age"}]},
         "subreason":{"runs":[{"text":"This video may be inappropriate for some users."}]}}}}}
        """;

    // Same response with hl=ko: "성인 인증하려면 로그인하세요" (escaped: test code has no Hangul literals).
    private const string AgeGatedKo = """
        {"playabilityStatus":{"status":"LOGIN_REQUIRED","reason":"성인 인증하려면 로그인하세요","desktopLegacyAgeGateReason":1}}
        """;

    private static PlayabilityInfo? Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return PlayabilityReader.Read(doc.RootElement);
    }

    [Fact]
    public void Reader_AgeGatedResponse_ReadsReasonSubreasonAndMarker()
    {
        var info = Read(AgeGatedEn);

        Assert.NotNull(info);
        Assert.Equal("LOGIN_REQUIRED", info.Status);
        Assert.Equal("Sign in to confirm your age", info.Reason);
        Assert.Equal("This video may be inappropriate for some users.", info.Subreason);
        Assert.True(info.HasAgeGate);
    }

    [Theory]
    [InlineData("""{"playabilityStatus":{"status":"OK"},"streamingData":{}}""")]
    [InlineData("""{"streamingData":{}}""")]
    public void Reader_Playable_ReturnsNull(string json) => Assert.Null(Read(json));

    [Fact]
    public void Reader_LiveStreamWithOkStatus_IsNotPlayable()
    {
        var info = Read("""{"playabilityStatus":{"status":"OK"},"videoDetails":{"isLive":true}}""");

        Assert.NotNull(info);
        Assert.Equal(PlaybackFailureKind.LiveOrUpcoming, PlaybackFailurePolicy.ClassifyPlayability(info));
    }

    [Fact]
    public void ThrowIfNotPlayable_ThrowsClassifiedExceptionWithYouTubesReason()
    {
        using var doc = JsonDocument.Parse(AgeGatedKo);

        var ex = Assert.Throws<PlaybackFailureException>(() => PlayabilityReader.ThrowIfNotPlayable(doc.RootElement, "abc"));

        Assert.Equal(PlaybackFailureKind.AgeRestricted, ex.Kind);
        Assert.StartsWith("성인", ex.Detail);
        Assert.Contains("abc", ex.Message);
    }

    [Theory]
    [InlineData(AgeGatedEn)]
    [InlineData(AgeGatedKo)]
    [InlineData("""{"playabilityStatus":{"status":"AGE_VERIFICATION_REQUIRED","reason":"anything"}}""")]
    [InlineData("""{"playabilityStatus":{"status":"AGE_CHECK_REQUIRED"}}""")]
    [InlineData("""{"playabilityStatus":{"status":"LOGIN_REQUIRED","reason":"This video may be inappropriate for some users."}}""")]
    public void AgeGate_InAnyLanguageOrStatus_IsAgeRestricted(string json)
        => Assert.Equal(PlaybackFailureKind.AgeRestricted, PlaybackFailurePolicy.ClassifyPlayability(Read(json)!));

    [Theory]
    [InlineData("LOGIN_REQUIRED", "Sign in to confirm you’re not a bot", PlaybackFailureKind.BotCheck)]
    [InlineData("LOGIN_REQUIRED", "Sign in to confirm you're not a bot", PlaybackFailureKind.BotCheck)]
    [InlineData("LOGIN_REQUIRED", "This video is private", PlaybackFailureKind.Private)]
    [InlineData("LOGIN_REQUIRED", "Please sign in", PlaybackFailureKind.SignInRequired)]
    [InlineData("ERROR", "This video is unavailable", PlaybackFailureKind.Removed)]
    [InlineData("ERROR", "This video has been removed by the uploader", PlaybackFailureKind.Removed)]
    [InlineData("UNPLAYABLE", "Video unavailable", PlaybackFailureKind.Unplayable)]
    [InlineData("UNPLAYABLE", "The uploader has not made this video available in your country", PlaybackFailureKind.RegionBlocked)]
    [InlineData("UNPLAYABLE", "Join this channel to get access to members-only content like this video", PlaybackFailureKind.MembersOnly)]
    [InlineData("UNPLAYABLE", "This video is only available to Music Premium members", PlaybackFailureKind.PremiumOnly)]
    [InlineData("LIVE_STREAM_OFFLINE", "Premieres in 2 hours", PlaybackFailureKind.LiveOrUpcoming)]
    [InlineData("CONTENT_CHECK_REQUIRED", null, PlaybackFailureKind.Unplayable)]
    [InlineData("SOMETHING_NEW", null, PlaybackFailureKind.Unknown)]
    public void ClassifyPlayability_StatusAndReason(string status, string? reason, PlaybackFailureKind expected)
        => Assert.Equal(expected, PlaybackFailurePolicy.ClassifyPlayability(new PlayabilityInfo(status, reason)));

    public static TheoryData<Exception, PlaybackFailureKind> Exceptions => new()
    {
        { new PlaybackFailureException(PlaybackFailureKind.PlayerScript, "x"), PlaybackFailureKind.PlayerScript },
        { new HttpRequestException("401", null, HttpStatusCode.Unauthorized), PlaybackFailureKind.SignInRequired },
        { new HttpRequestException("403", null, HttpStatusCode.Forbidden), PlaybackFailureKind.StreamRejected },
        { new HttpRequestException("410", null, HttpStatusCode.Gone), PlaybackFailureKind.StreamRejected },
        { new HttpRequestException("429", null, HttpStatusCode.TooManyRequests), PlaybackFailureKind.BotCheck },
        { new HttpRequestException("No such host is known.", new SocketException(11001)), PlaybackFailureKind.Network },
        { new TaskCanceledException("timeout", new TimeoutException()), PlaybackFailureKind.Timeout },
        { new TimeoutException(), PlaybackFailureKind.Timeout },
        { new InvalidOperationException("wrapped", new HttpRequestException("403", null, HttpStatusCode.Forbidden)), PlaybackFailureKind.StreamRejected },
        { new InvalidOperationException("Something else"), PlaybackFailureKind.Unknown },
    };

    [Theory]
    [MemberData(nameof(Exceptions))]
    public void Classify_Exceptions(Exception exception, PlaybackFailureKind expected)
        => Assert.Equal(expected, PlaybackFailurePolicy.Classify(exception));

    [Fact]
    public void Classify_HttpClientTimeout_IsTimeoutUnlessTheCallerCancelled()
    {
        // HttpClient.Timeout throws a TaskCanceledException that no caller asked for. It used to escape
        // every catch ("not OperationCanceledException") and left the player on "Opening" for good.
        var timeout = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");

        Assert.Equal(PlaybackFailureKind.Timeout, PlaybackFailurePolicy.Classify(timeout));
    }

    [Theory]
    [InlineData(PlaybackFailureKind.AgeRestricted, false)]
    [InlineData(PlaybackFailureKind.Private, false)]
    [InlineData(PlaybackFailureKind.Removed, false)]
    [InlineData(PlaybackFailureKind.RegionBlocked, false)]
    [InlineData(PlaybackFailureKind.SignInRequired, false)]
    [InlineData(PlaybackFailureKind.Network, false)]
    [InlineData(PlaybackFailureKind.Timeout, false)]
    [InlineData(PlaybackFailureKind.Unplayable, true)]
    [InlineData(PlaybackFailureKind.BotCheck, true)]
    [InlineData(PlaybackFailureKind.StreamRejected, true)]
    [InlineData(PlaybackFailureKind.PlayerScript, true)]
    [InlineData(PlaybackFailureKind.Unknown, true)]
    public void TokenRetry_OnlyWhenATokenOrScriptCouldHelp(PlaybackFailureKind kind, bool expected)
        => Assert.Equal(expected, PlaybackFailurePolicy.CanRetryWithFreshToken(kind));

    [Fact]
    public void Decide_TrackSpecificFailureDuringAutoAdvance_Skips()
        => Assert.Equal(
            PlaybackFailureAction.SkipToNext,
            PlaybackFailurePolicy.Decide(PlaybackFailureKind.AgeRestricted, reachedByAutoAdvance: true, hasNext: true, consecutiveSkips: 0));

    [Fact]
    public void Decide_TrackTheUserPicked_Stops()
        => Assert.Equal(
            PlaybackFailureAction.Stop,
            PlaybackFailurePolicy.Decide(PlaybackFailureKind.AgeRestricted, reachedByAutoAdvance: false, hasNext: true, consecutiveSkips: 0));

    [Fact]
    public void Decide_NothingToSkipTo_Stops()
        => Assert.Equal(
            PlaybackFailureAction.Stop,
            PlaybackFailurePolicy.Decide(PlaybackFailureKind.Removed, reachedByAutoAdvance: true, hasNext: false, consecutiveSkips: 0));

    [Theory]
    [InlineData(PlaybackFailureKind.Network)]
    [InlineData(PlaybackFailureKind.Timeout)]
    [InlineData(PlaybackFailureKind.SignInRequired)]
    [InlineData(PlaybackFailureKind.BotCheck)]
    [InlineData(PlaybackFailureKind.NoAudioOutput)]
    [InlineData(PlaybackFailureKind.StreamRejected)]
    public void Decide_FailureTheNextTrackWouldHitToo_Stops(PlaybackFailureKind kind)
        => Assert.Equal(
            PlaybackFailureAction.Stop,
            PlaybackFailurePolicy.Decide(kind, reachedByAutoAdvance: true, hasNext: true, consecutiveSkips: 0));

    [Fact]
    public void Decide_LongRunOfSkips_Stops()
    {
        Assert.Equal(
            PlaybackFailureAction.SkipToNext,
            PlaybackFailurePolicy.Decide(PlaybackFailureKind.Removed, true, true, PlaybackFailurePolicy.MaxConsecutiveSkips - 1));
        Assert.Equal(
            PlaybackFailureAction.Stop,
            PlaybackFailurePolicy.Decide(PlaybackFailureKind.Removed, true, true, PlaybackFailurePolicy.MaxConsecutiveSkips));
    }

    [Fact]
    public void Describe_EveryKindHasItsOwnMessage()
    {
        var messages = Enum.GetValues<PlaybackFailureKind>()
            .Select(kind => PlaybackFailurePolicy.Describe(kind, detail: null))
            .ToList();

        Assert.Equal(messages.Count, messages.Distinct().Count());
    }

    [Fact]
    public void Describe_DetailOnlyWhereNothingBetterIsKnown()
    {
        // (The test Loc stub returns the key, and Format appends the arguments.)
        Assert.Equal("PlaybackFailure_AgeRestricted", PlaybackFailurePolicy.Describe(PlaybackFailureKind.AgeRestricted, "Sign in to confirm your age"));
        Assert.Equal("PlaybackFailure_UnplayableFormat(Video unavailable)", PlaybackFailurePolicy.Describe(PlaybackFailureKind.Unplayable, "Video unavailable"));
        Assert.Equal("PlaybackFailure_UnknownFormat(boom)", PlaybackFailurePolicy.Describe(PlaybackFailureKind.Unknown, "boom"));
        Assert.Equal("PlaybackFailure_Unknown", PlaybackFailurePolicy.Describe(PlaybackFailureKind.Unknown, " "));
    }
}
