using Boombox.Playback;
using Xunit;

namespace Boombox.Tests;

public sealed class UnsupportedSourcePolicyTests
{
    private sealed class FakeAudioOutput(bool present) : IAudioOutputPresence
    {
        public int Checks { get; private set; }

        public bool HasAudioOutput()
        {
            Checks++;
            return present;
        }
    }

    [Fact]
    public void NoAudioDevice_DoesNotBlameOpus()
    {
        var output = new FakeAudioOutput(present: false);

        var action = UnsupportedSourcePolicy.Decide(true, "audio/webm; codecs=\"opus\"", opusRetryAlreadyAttempted: false, output);

        // Not RetryWithAac: Opus stays enabled and no AAC retry happens; the engine shows the no-device error.
        Assert.Equal(UnsupportedSourceAction.NoAudioOutput, action);
        Assert.Equal(1, output.Checks);
    }

    [Fact]
    public void NoAudioDevice_AfterAnEarlierAacRetry_StillReportsNoDevice()
    {
        var action = UnsupportedSourcePolicy.Decide(true, "audio/webm", opusRetryAlreadyAttempted: true, new FakeAudioOutput(false));

        Assert.Equal(UnsupportedSourceAction.NoAudioOutput, action);
    }

    [Fact]
    public void DevicePresent_KeepsOpusToAacFallback()
    {
        var output = new FakeAudioOutput(present: true);

        Assert.Equal(
            UnsupportedSourceAction.RetryWithAac,
            UnsupportedSourcePolicy.Decide(true, "audio/webm; codecs=\"opus\"", opusRetryAlreadyAttempted: false, output));
        Assert.Equal(
            UnsupportedSourceAction.Fail,
            UnsupportedSourcePolicy.Decide(true, "audio/webm; codecs=\"opus\"", opusRetryAlreadyAttempted: true, output));
    }

    [Theory]
    [InlineData(false, "audio/webm")]
    [InlineData(true, "audio/mp4")]
    [InlineData(true, null)]
    public void NotAnUnsupportedWebmSource_FailsWithoutCheckingTheDevice(bool sourceNotSupported, string? mime)
    {
        var output = new FakeAudioOutput(present: false);

        Assert.Equal(
            UnsupportedSourceAction.Fail,
            UnsupportedSourcePolicy.Decide(sourceNotSupported, mime, opusRetryAlreadyAttempted: false, output));
        Assert.Equal(0, output.Checks);
    }
}
