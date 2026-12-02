namespace Boombox.Playback;

/// <summary>Whether the session has anywhere to play audio to. A seam so the policy can be tested.</summary>
public interface IAudioOutputPresence
{
    bool HasAudioOutput();
}

/// <summary>What to do with a stream Media Foundation reported as <c>SourceNotSupported</c>.</summary>
public enum UnsupportedSourceAction
{
    /// <summary>Report the failure as it is.</summary>
    Fail,

    /// <summary>The Opus decoder is really missing: turn Opus off for the session and retry with AAC.</summary>
    RetryWithAac,

    /// <summary>
    /// There is no audio output device (e.g. a disconnected RDP session). Media Foundation then
    /// fails every source the same way, so this says nothing about Opus support.
    /// </summary>
    NoAudioOutput,
}

public static class UnsupportedSourcePolicy
{
    public static UnsupportedSourceAction Decide(
        bool sourceNotSupported,
        string? mimeType,
        bool opusRetryAlreadyAttempted,
        IAudioOutputPresence output)
    {
        if (!sourceNotSupported ||
            mimeType is null ||
            !mimeType.Contains("webm", StringComparison.OrdinalIgnoreCase))
        {
            return UnsupportedSourceAction.Fail;
        }

        if (!output.HasAudioOutput())
        {
            return UnsupportedSourceAction.NoAudioOutput;
        }

        return opusRetryAlreadyAttempted ? UnsupportedSourceAction.Fail : UnsupportedSourceAction.RetryWithAac;
    }
}
