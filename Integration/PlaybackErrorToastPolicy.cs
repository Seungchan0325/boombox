using Boombox.Core.Models;

namespace Boombox.Integration;

/// <summary>A playback-failure toast to show (or to update in place, without popping up again).</summary>
/// <param name="Track">The track that failed last.</param>
/// <param name="Reason">The error text the player shows for it.</param>
/// <param name="FailureCount">Failures folded into this toast (more than 1 when they came in a burst).</param>
/// <param name="Silent">Replace the toast already shown without displaying it again.</param>
public sealed record PlaybackErrorToast(Track Track, string Reason, int FailureCount, bool Silent);

/// <summary>
/// Decides when a playback failure becomes a toast: only while the window is hidden in the tray
/// (where the player's error banner can't be seen), once per failed track, and a burst of failures
/// (e.g. several unavailable tracks in a row) folds into one toast instead of popping up each time.
/// Snapshots arrive on several threads; calls are serialized.
/// </summary>
public sealed class PlaybackErrorToastPolicy
{
    /// <summary>A failure within this time of the previous one joins its toast.</summary>
    public static readonly TimeSpan BurstWindow = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();

    // The failure already handled: the engine keeps republishing the error snapshot until another
    // track opens, and a failure seen while the window was open was already shown as a banner.
    private string? _handledVideoId;
    private string? _handledReason;

    private DateTimeOffset? _lastToastFailureAt;
    private int _burstCount;

    public PlaybackErrorToast? OnSnapshot(PlaybackSnapshot snapshot, bool isHiddenInTray, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (snapshot.Status == PlaybackStatus.Playing)
            {
                // Playing again: a later failure of the same track is a new one.
                _handledVideoId = null;
                _handledReason = null;
                return null;
            }

            if (snapshot.Status != PlaybackStatus.Error ||
                snapshot.CurrentTrack is not { } track ||
                string.IsNullOrWhiteSpace(snapshot.ErrorMessage))
            {
                return null;
            }

            if (string.Equals(_handledVideoId, track.VideoId, StringComparison.Ordinal) &&
                string.Equals(_handledReason, snapshot.ErrorMessage, StringComparison.Ordinal))
            {
                return null;
            }

            _handledVideoId = track.VideoId;
            _handledReason = snapshot.ErrorMessage;

            if (!isHiddenInTray)
            {
                return null;
            }

            var inBurst = _lastToastFailureAt is { } last && now - last < BurstWindow;
            _lastToastFailureAt = now;
            _burstCount = inBurst ? _burstCount + 1 : 1;
            return new PlaybackErrorToast(track, snapshot.ErrorMessage, _burstCount, Silent: inBurst);
        }
    }

    /// <summary>The window is back: its banner shows the error, so the next failure starts afresh.</summary>
    public void OnWindowShown()
    {
        lock (_gate)
        {
            _lastToastFailureAt = null;
            _burstCount = 0;
        }
    }
}
