using System.Text.Json;
using Boombox.Core.Models;

namespace Boombox.Storage;

/// <summary>
/// Persists and restores playback state (current track, position, volume, shuffle/repeat, and up to 500 queue tracks)
/// in the SQLite playback_state singleton row (id = 1).
/// </summary>
public sealed class PlaybackStateRepository
{
    public const int MaxPersistedQueueItems = 500;

    private readonly BoomboxDatabase _database;

    public PlaybackStateRepository(BoomboxDatabase database)
    {
        _database = database;
    }

    public PersistedPlaybackState? Load()
    {
        try
        {
            using var conn = _database.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT current_video_id, position_ms, volume, is_muted, is_shuffle, repeat_mode, current_index, queue_json
                FROM playback_state
                WHERE id = 1;
                """;

            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            var currentVideoId = reader.IsDBNull(0) ? null : reader.GetString(0);
            var positionMs = Math.Max(0L, reader.GetInt64(1));
            var volume = Math.Clamp(reader.GetDouble(2), 0.0, 1.0);
            var isMuted = reader.GetInt32(3) != 0;
            var isShuffle = reader.GetInt32(4) != 0;
            var repeatMode = (RepeatMode)Math.Clamp(reader.GetInt32(5), 0, 2);
            var currentIndex = reader.GetInt32(6);
            var queueJson = reader.IsDBNull(7) ? "[]" : reader.GetString(7);

            var queue = JsonSerializer.Deserialize(queueJson, StorageJsonContext.Default.TrackArray) ?? [];
            Track? currentTrack = null;
            if (currentIndex >= 0 && currentIndex < queue.Length)
            {
                currentTrack = queue[currentIndex];
            }
            else if (!string.IsNullOrWhiteSpace(currentVideoId))
            {
                currentTrack = queue.FirstOrDefault(t => string.Equals(t.VideoId, currentVideoId, StringComparison.Ordinal));
                if (currentTrack is not null)
                {
                    currentIndex = Array.IndexOf(queue, currentTrack);
                }
            }

            return new PersistedPlaybackState(
                CurrentTrack: currentTrack,
                PositionMs: positionMs,
                Volume: volume,
                IsMuted: isMuted,
                IsShuffleEnabled: isShuffle,
                RepeatMode: repeatMode,
                CurrentIndex: currentIndex,
                Queue: queue);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Keeps at most <see cref="MaxPersistedQueueItems"/> tracks, in a window around the current
    /// track; taking the first N lost the current track when it was past position N.
    /// </summary>
    internal static (Track[] Queue, int CurrentIndex) BoundQueue(IReadOnlyList<Track> queue, int currentIndex)
    {
        if (queue.Count <= MaxPersistedQueueItems)
        {
            var index = currentIndex >= 0 && currentIndex < queue.Count ? currentIndex : -1;
            return (queue.ToArray(), index);
        }

        var anchor = currentIndex >= 0 && currentIndex < queue.Count ? currentIndex : 0;
        var start = Math.Clamp(anchor - (MaxPersistedQueueItems / 2), 0, queue.Count - MaxPersistedQueueItems);
        var window = queue.Skip(start).Take(MaxPersistedQueueItems).ToArray();
        return (window, currentIndex >= 0 && currentIndex < queue.Count ? currentIndex - start : -1);
    }

    public void Save(PersistedPlaybackState state)
    {
        try
        {
            var (boundedQueue, boundedIndex) = BoundQueue(state.Queue, state.CurrentIndex);

            var queueJson = JsonSerializer.Serialize(boundedQueue, StorageJsonContext.Default.TrackArray);

            using var conn = _database.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO playback_state (
                    id, current_video_id, position_ms, volume, is_muted, is_shuffle, repeat_mode, current_index, queue_json, updated_utc
                ) VALUES (
                    1, $vid, $pos, $vol, $muted, $shuf, $rep, $idx, $queue, $utc
                )
                ON CONFLICT(id) DO UPDATE SET
                    current_video_id = excluded.current_video_id,
                    position_ms = excluded.position_ms,
                    volume = excluded.volume,
                    is_muted = excluded.is_muted,
                    is_shuffle = excluded.is_shuffle,
                    repeat_mode = excluded.repeat_mode,
                    current_index = excluded.current_index,
                    queue_json = excluded.queue_json,
                    updated_utc = excluded.updated_utc;
                """;

            cmd.Parameters.AddWithValue("$vid", (object?)state.CurrentTrack?.VideoId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pos", Math.Max(0L, state.PositionMs));
            cmd.Parameters.AddWithValue("$vol", Math.Clamp(state.Volume, 0.0, 1.0));
            cmd.Parameters.AddWithValue("$muted", state.IsMuted ? 1 : 0);
            cmd.Parameters.AddWithValue("$shuf", state.IsShuffleEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$rep", (int)state.RepeatMode);
            cmd.Parameters.AddWithValue("$idx", boundedIndex);
            cmd.Parameters.AddWithValue("$queue", queueJson);
            cmd.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        catch
        {
            // Non-fatal persistence failure.
        }
    }
}
