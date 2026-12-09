namespace Boombox.Core.Models;

public sealed record StoredCookie(
    string Name,
    string Value,
    string Domain,
    string Path,
    double ExpiresUnixSeconds,
    bool IsSecure,
    bool IsHttpOnly,
    int SameSite);

public sealed record AuthBootstrapMetadata(
    string? DataSyncId,
    string? VisitorData,
    string? ClientVersion,
    string? ApiKey,
    string? AccountName = null,
    string? AccountAvatarUrl = null);

public sealed record PoTokenResult(
    string Token,
    string BindingKey,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public enum PremiumStatus
{
    Unknown = 0,
    Active = 1,
    NotSubscribed = 2,
    GracePeriodOffline = 3,
    SessionExpired = 4
}

public sealed record PremiumVerificationResult(
    PremiumStatus Status,
    DateTimeOffset VerifiedAtUtc,
    string? Reason = null);

public enum PlaybackStatus
{
    Stopped = 0,
    Opening = 1,
    Buffering = 2,
    Playing = 3,
    Paused = 4,
    Error = 5
}

public enum RepeatMode
{
    Off = 0,
    All = 1,
    One = 2
}

public sealed record PlaybackSnapshot(
    Track? CurrentTrack,
    PlaybackStatus Status,
    TimeSpan Position,
    TimeSpan Duration,
    double Volume,
    bool IsMuted,
    bool IsShuffleEnabled,
    RepeatMode RepeatMode,
    bool CanGoPrevious,
    bool CanGoNext,
    string? ActiveAudioDeviceId = null,
    string? ErrorMessage = null)
{
    public static PlaybackSnapshot Empty { get; } = new(
        CurrentTrack: null,
        Status: PlaybackStatus.Stopped,
        Position: TimeSpan.Zero,
        Duration: TimeSpan.Zero,
        Volume: 0.8,
        IsMuted: false,
        IsShuffleEnabled: false,
        RepeatMode: RepeatMode.Off,
        CanGoPrevious: false,
        CanGoNext: false);
}

public sealed record SyncedLyricLine(
    TimeSpan Timestamp,
    string Text);

public sealed record LyricsDocument(
    string VideoId,
    string Source,
    IReadOnlyList<SyncedLyricLine> SyncedLines,
    string? PlainText,
    string? Attribution = null)
{
    public bool HasSyncedLyrics => SyncedLines.Count > 0;
    public bool HasPlainText => !string.IsNullOrWhiteSpace(PlainText);
    public bool IsInstrumental => string.Equals(Source, "instrumental", StringComparison.Ordinal);
}

public sealed record AppSettings(
    string Theme = "System",
    string Language = "System", // See AppLanguageSetting; applied at startup.
    AudioQuality StreamingQuality = AudioQuality.High,
    AudioQuality OfflineQuality = AudioQuality.High,
    // No longer user-selectable or read at startup (always Opus first); kept so older settings.json
    // files still load. See docs/02-native-playback.md §3.3.
    CodecPreference CodecPreference = CodecPreference.OpusFirst,
    bool EnableLoudnessNormalization = true,
    long SmartCacheMaxBytes = 2L * 1024 * 1024 * 1024,
    bool EnableOfflinePlaylistAutoSync = true,
    bool MinimizeToTrayOnClose = true,
    bool EnableBackgroundTrackToasts = true,
    string? PreferredAudioDeviceId = null,
    bool PauseOnAudioDeviceRemoval = true,
    // Continue with similar tracks when the queue ends (YouTube Music "자동재생").
    bool EnableAutoplay = true,
    DataSaverMode DataSaver = DataSaverMode.MeteredOnly);

/// <summary>When data saver applies (see <see cref="Boombox.Core.DataSaverPolicy"/>). Stored as a number.</summary>
public enum DataSaverMode
{
    Off = 0,
    MeteredOnly = 1, // Windows marks the connection as metered (or roaming / over its data limit).
    Always = 2
}
