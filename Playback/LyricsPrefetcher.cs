using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;

namespace Boombox.Playback;

/// <summary>
/// Looks up lyrics while a song plays, whether or not a lyrics view is open, and for the next song
/// when playback gets it ready. The lookup fills the lyrics cache, and a view opened while it runs
/// waits for the same lookup (<see cref="ILyricsService"/> shares it), so lyrics appear sooner.
/// Nothing runs while the window is in the tray; a view shown later asks for itself.
/// </summary>
public sealed class LyricsPrefetcher
{
    private readonly ILyricsService _lyrics;
    private readonly UiActivityGate _uiGate;
    private string? _lastVideoId;

    public LyricsPrefetcher(
        IAudioPlaybackEngine engine,
        DeferredPlaybackQueueController queue,
        ILyricsService lyrics,
        UiActivityGate uiGate)
    {
        _lyrics = lyrics;
        _uiGate = uiGate;
        engine.SnapshotChanged += OnSnapshotChanged;
        // A next track without a known length waits until it plays: a lookup without the length
        // can't accept an LRCLIB search match and would cache a worse answer.
        queue.NextTrackPrefetching += (_, next) =>
        {
            if (next.Duration > TimeSpan.Zero)
            {
                Prefetch(next, "next");
            }
        };
    }

    private void OnSnapshotChanged(object? sender, PlaybackSnapshot snapshot)
    {
        // Once per song, when it actually plays: playback start has the network first.
        if (snapshot is { Status: PlaybackStatus.Playing, CurrentTrack: { } track } &&
            !string.Equals(Volatile.Read(ref _lastVideoId), track.VideoId, StringComparison.Ordinal))
        {
            Volatile.Write(ref _lastVideoId, track.VideoId);

            // Same as the lyrics view: the queue's Track may not know its length yet, and LRCLIB
            // matching needs it (this lookup is shared with the view's).
            if (track.Duration <= TimeSpan.Zero && snapshot.Duration > TimeSpan.Zero)
            {
                track = track with { Duration = snapshot.Duration };
            }

            Prefetch(track, "current");
        }
    }

    private void Prefetch(Track track, string reason)
    {
        if (!_uiGate.IsUiActive || string.IsNullOrWhiteSpace(track.VideoId))
        {
            return;
        }

        PerfLog.Write("Lyrics", $"{track.VideoId} prefetch ({reason})");
        _ = Task.Run(async () =>
        {
            try
            {
                await _lyrics.GetLyricsAsync(track).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Offline or a provider down: the view shows its own error and retry.
                DiagLog.Write("Lyrics", $"Prefetch failed for {track.VideoId}: {ex.Message}");
            }
        });
    }
}
