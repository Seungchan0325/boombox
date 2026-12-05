namespace Boombox.Playback;

/// <summary>
/// Decisions for output-device hot-plug recovery (02-native-playback.md §5.1.3). Kept free of
/// WinRT types so it can be unit-tested.
/// </summary>
public static class AudioDeviceRecoveryPolicy
{
    /// <summary>Wait this long after <c>DeviceWatcher.Removed</c> before treating it as a real unplug (Bluetooth A2DP ↔ HFP re-enumeration).</summary>
    public static readonly TimeSpan RemovalDebounce = TimeSpan.FromMilliseconds(300);

    /// <summary>A pinned device that comes back within this window is re-selected automatically.</summary>
    public static readonly TimeSpan AutoReturnWindow = TimeSpan.FromSeconds(30);

    private const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
    private const int MfEAudioPlaybackDeviceInvalidated = unchecked((int)0xC00D4E86);

    public static bool IsDeviceInvalidatedHResult(int hresult)
        => hresult is AudclntEDeviceInvalidated or MfEAudioPlaybackDeviceInvalidated;

    /// <summary>
    /// Whether a device that just re-appeared should be pinned again: it must be the device that was
    /// lost, it must return inside <see cref="AutoReturnWindow"/>, and the user must not have picked
    /// another device in the meantime.
    /// </summary>
    public static bool ShouldAutoReturn(
        string? lostDeviceId,
        DateTimeOffset? lostAtUtc,
        string addedDeviceId,
        DateTimeOffset nowUtc,
        bool userChangedDeviceSinceLoss)
    {
        if (userChangedDeviceSinceLoss ||
            string.IsNullOrEmpty(lostDeviceId) ||
            lostAtUtc is not { } lostAt ||
            !string.Equals(lostDeviceId, addedDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var elapsed = nowUtc - lostAt;
        return elapsed >= TimeSpan.Zero && elapsed <= AutoReturnWindow;
    }

    /// <summary>
    /// What happens after playback fell back from a lost pinned device to the default one.
    /// <paramref name="wasPlaying"/> must be the state from before the loss: the engine rebuilds a
    /// dead pipeline paused, so reading the state afterwards always says "paused".
    /// Resume: keep playing on the default device ("pause on removal" off).
    /// ReportPaused: the notice says playback was paused ("pause on removal" on).
    /// </summary>
    public static (bool Resume, bool ReportPaused) AfterPinnedDeviceLoss(bool wasPlaying, bool pauseOnRemoval)
        => (wasPlaying && !pauseOnRemoval, wasPlaying && pauseOnRemoval);

    /// <summary>
    /// Whether a removal concerns playback at all: only a pinned device matters, because with
    /// "follow system default" Windows re-routes the stream on its own.
    /// </summary>
    public static bool IsPinnedDeviceRemoval(string? pinnedDeviceId, string removedDeviceId)
        => !string.IsNullOrEmpty(pinnedDeviceId) &&
           string.Equals(pinnedDeviceId, removedDeviceId, StringComparison.OrdinalIgnoreCase);
}
