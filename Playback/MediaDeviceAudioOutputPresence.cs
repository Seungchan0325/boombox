using Windows.Media.Devices;

namespace Boombox.Playback;

/// <summary>Asks Windows for the default render endpoint; none means there is no audio output.</summary>
public sealed class MediaDeviceAudioOutputPresence : IAudioOutputPresence
{
    public bool HasAudioOutput()
    {
        try
        {
            return !string.IsNullOrEmpty(MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default));
        }
        catch (Exception ex)
        {
            // Unknown: keep the existing Opus fallback rather than blaming the device.
            Boombox.Core.DiagLog.Write("Player", $"Audio output check failed: {ex.Message}");
            return true;
        }
    }
}
