using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Boombox.Core;
using Boombox.Core.Models;
using Microsoft.Data.Sqlite;

namespace Boombox.Storage;

/// <summary>
/// Tracks, albums and playlists the user saved for offline use (Tier 1). Files live in
/// <c>LocalState\offline</c> and, unlike the smart cache, are never evicted.
/// </summary>
/// <remarks>
/// A track is kept while it's saved on its own (<c>is_manual_pin</c>) or is in at least one saved
/// collection. YouTube Music leaves some tracks out of its responses without saying why, so a track
/// that disappears from a synced list first stays for <see cref="MissingGracePeriod"/>. Write methods throw on failure so the UI can report it; <see cref="TryGet"/> never does.
/// </remarks>
public sealed class OfflineRepository
{
    public const string TempExtension = ".part";

    public static readonly TimeSpan MissingGracePeriod = TimeSpan.FromDays(7);

    private readonly BoomboxDatabase _database;
    private readonly TimeProvider _time;
    private readonly string _artDirectory;
    private readonly Lock _gate = new();

    // Files that failed to play in this run, until a new download replaces them.
    private readonly HashSet<string> _rejected = new(StringComparer.Ordinal);

    public OfflineRepository(BoomboxDatabase database, string? rootDirectory = null, TimeProvider? time = null)
    {
        _database = database;
        _time = time ?? TimeProvider.System;
        var root = rootDirectory ?? GetDefaultRoot();
        AudioDirectory = Path.Combine(root, "audio");
        _artDirectory = Path.Combine(root, "art");
    }

    public string AudioDirectory { get; }

    /// <summary>Something shown on the offline page changed. Raised on any thread.</summary>
    public event EventHandler? Changed;

    /// <summary>A track is waiting to be downloaded. Raised on any thread.</summary>
    public event EventHandler? WorkQueued;

    private static string GetDefaultRoot() => Path.Combine(AppDataPaths.GetLocalFolderPath(), "offline");

    // ── Playback ────────────────────────────────────────────────────────────────

    /// <summary>The saved file, or null. WebM (Opus) files are skipped when Opus can't be decoded.</summary>
    public ResolvedAudioStream? TryGet(string videoId, bool isOpusSupported)
    {
        try
        {
            ResolvedAudioStream? stream = null;
            lock (_gate)
            {
                if (_rejected.Contains(videoId))
                {
                    return null;
                }

                using var conn = _database.OpenConnection();
                using var cmd = Command(
                    conn,
                    """
                    SELECT file_name, itag, mime_type, size_bytes, loudness_db, bitrate_bps, quality, codec, opus
                    FROM offline_tracks WHERE video_id = $id AND state = $state;
                    """,
                    ("$id", videoId),
                    ("$state", (int)OfflineTrackState.Completed));
                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                {
                    return null;
                }

                var path = AudioPath(reader.GetString(0));
                var mimeType = reader.GetString(2);
                var size = reader.GetInt64(3);
                if (!isOpusSupported && mimeType.Contains("webm", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (IsIntact(path, size))
                {
                    stream = new ResolvedAudioStream(
                        VideoId: videoId,
                        Itag: reader.GetInt32(1),
                        MimeType: mimeType,
                        ContentLength: size,
                        Source: new LocalFileStreamSource(path, IsOffline: true),
                        ExpiresAtUtc: DateTimeOffset.MaxValue,
                        LoudnessDb: reader.IsDBNull(4) ? null : reader.GetDouble(4),
                        BitrateBps: reader.IsDBNull(5) ? null : reader.GetInt32(5),
                        Profile: new StreamProfile(
                            (AudioQuality)reader.GetInt32(6),
                            (CodecPreference)reader.GetInt32(7),
                            reader.GetInt32(8) != 0));
                }
            }

            if (stream is null)
            {
                RequestRedownload(videoId);
            }

            return stream;
        }
        catch (Exception ex)
        {
            DiagLog.Write("Offline", $"Lookup failed for {videoId}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The saved file is missing or failed to play: download it again. The old file is only
    /// replaced once the new one is complete.
    /// </summary>
    public void RequestRedownload(string videoId)
    {
        lock (_gate)
        {
            _rejected.Add(videoId);
            try
            {
                using var conn = _database.OpenConnection();
                Execute(
                    conn,
                    "UPDATE offline_tracks SET state = 0, retry_count = 0, queued_order = $order WHERE video_id = $id AND state = 2;",
                    ("$id", videoId),
                    ("$order", NextOrder(conn)));
            }
            catch (Exception ex)
            {
                DiagLog.Write("Offline", $"Could not requeue {videoId}: {ex.Message}");
            }
        }

        DiagLog.Write("Offline", $"Redownload requested for {videoId}");
        NotifyQueued();
    }

    // ── Saving and removing ─────────────────────────────────────────────────────

    public void PinTrack(Track track)
    {
        Write((conn, _) =>
        {
            UpsertTrack(conn, track);
            Execute(conn, "UPDATE offline_tracks SET is_manual_pin = 1 WHERE video_id = $id;", ("$id", track.VideoId));
        });
        NotifyQueued();
    }

    /// <summary>Removes the individual save; the track stays if a saved collection contains it.</summary>
    public void UnpinTrack(string videoId)
        => Write((conn, files) =>
        {
            Execute(conn, "UPDATE offline_tracks SET is_manual_pin = 0 WHERE video_id = $id;", ("$id", videoId));
            DeleteUnreferenced(conn, files);
        });

    /// <summary>Saves a collection, or updates it if it's already saved.</summary>
    public void SaveCollection(OfflineCollection collection, IReadOnlyList<Track> tracks)
    {
        Write((conn, files) =>
        {
            Execute(
                conn,
                """
                INSERT INTO offline_playlists (playlist_id, title, thumbnail_url, auto_sync, account_key, last_synced_utc)
                VALUES ($id, $title, $thumb, $sync, $account, $now)
                ON CONFLICT(playlist_id) DO UPDATE SET
                    title = excluded.title,
                    thumbnail_url = excluded.thumbnail_url,
                    auto_sync = excluded.auto_sync,
                    account_key = excluded.account_key,
                    last_synced_utc = excluded.last_synced_utc;
                """,
                ("$id", collection.BrowseId),
                ("$title", collection.Title),
                ("$thumb", collection.ThumbnailUrl),
                ("$sync", collection.AutoSync ? 1 : 0),
                ("$account", collection.AccountKey),
                ("$now", _time.GetUtcNow().ToUnixTimeMilliseconds()));
            ReplaceItems(conn, collection.BrowseId, tracks, files);
        });
        NotifyQueued();
    }

    /// <summary>
    /// Applies a synced track list, keeping saved tracks that are missing from it for the grace
    /// period. Does nothing if the user removed the collection meanwhile.
    /// </summary>
    public bool UpdateCollection(string browseId, string title, string? thumbnailUrl, IReadOnlyList<Track> tracks)
    {
        var updated = false;
        Write((conn, files) =>
        {
            updated = Execute(
                conn,
                """
                UPDATE offline_playlists SET title = $title, thumbnail_url = $thumb, last_synced_utc = $now
                WHERE playlist_id = $id;
                """,
                ("$id", browseId),
                ("$title", title),
                ("$thumb", thumbnailUrl),
                ("$now", _time.GetUtcNow().ToUnixTimeMilliseconds())) > 0;
            if (updated)
            {
                ReplaceItems(conn, browseId, tracks, files);
            }
        });

        if (updated)
        {
            NotifyQueued();
        }

        return updated;
    }

    /// <summary>Removes a collection and the tracks nothing else keeps.</summary>
    public void RemoveCollection(string browseId)
        => Write((conn, files) =>
        {
            Execute(conn, "DELETE FROM offline_playlist_items WHERE playlist_id = $id;", ("$id", browseId));
            Execute(conn, "DELETE FROM offline_playlists WHERE playlist_id = $id;", ("$id", browseId));
            DeleteUnreferenced(conn, files);
        });

    public void RetryFailed()
    {
        Write((conn, _) => Execute(
            conn,
            "UPDATE offline_tracks SET state = 0, retry_count = 0, last_error = NULL WHERE state = 3;"));
        NotifyQueued();
    }

    // ── Queries ─────────────────────────────────────────────────────────────────

    public bool IsPinned(string videoId)
        => Scalar("SELECT COUNT(*) FROM offline_tracks WHERE video_id = $id AND is_manual_pin = 1;", ("$id", videoId)) > 0;

    public bool IsCollectionSaved(string browseId)
        => Scalar("SELECT COUNT(*) FROM offline_playlists WHERE playlist_id = $id;", ("$id", browseId)) > 0;

    public long GetTotalSizeBytes() => Scalar("SELECT COALESCE(SUM(size_bytes), 0) FROM offline_tracks;");

    /// <summary>Tracks of a saved collection in its order, or every saved track (newest first) for null.</summary>
    public IReadOnlyList<OfflineTrack> GetTracks(string? browseId = null)
    {
        const string Columns = "t.track_json, t.state, t.is_manual_pin, t.size_bytes, t.last_error";
        var isMissing = browseId is null ? "0" : "i.missing_since_utc IS NOT NULL";
        lock (_gate)
        {
            using var conn = _database.OpenConnection();
            using var cmd = browseId is null
                ? Command(conn, $"SELECT {Columns}, {isMissing} FROM offline_tracks t ORDER BY t.added_order DESC;")
                : Command(
                    conn,
                    $"""
                    SELECT {Columns}, {isMissing} FROM offline_playlist_items i
                    JOIN offline_tracks t ON t.video_id = i.video_id
                    WHERE i.playlist_id = $id ORDER BY i.position;
                    """,
                    ("$id", browseId));

            var tracks = new List<OfflineTrack>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (JsonSerializer.Deserialize(reader.GetString(0), StorageJsonContext.Default.Track) is { } track)
                {
                    tracks.Add(new OfflineTrack(
                        track,
                        (OfflineTrackState)reader.GetInt32(1),
                        reader.GetInt32(2) != 0,
                        reader.GetInt64(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4))
                    {
                        IsMissingFromCollection = reader.GetInt32(5) != 0
                    });
                }
            }

            return tracks;
        }
    }

    public IReadOnlyList<OfflineCollection> GetCollections()
    {
        lock (_gate)
        {
            using var conn = _database.OpenConnection();
            using var cmd = Command(
                conn,
                """
                SELECT p.playlist_id, p.title, p.thumbnail_url, p.auto_sync, p.account_key, p.last_synced_utc,
                    (SELECT COUNT(*) FROM offline_playlist_items i WHERE i.playlist_id = p.playlist_id),
                    (SELECT COUNT(*) FROM offline_playlist_items i JOIN offline_tracks t ON t.video_id = i.video_id
                        WHERE i.playlist_id = p.playlist_id AND t.state = 2)
                FROM offline_playlists p ORDER BY p.title COLLATE NOCASE;
                """);

            var collections = new List<OfflineCollection>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                collections.Add(new OfflineCollection(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetInt32(3) != 0,
                    reader.IsDBNull(4) ? null : reader.GetString(4))
                {
                    LastSyncedUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)),
                    TrackCount = reader.GetInt32(6),
                    CompletedCount = reader.GetInt32(7)
                });
            }

            return collections;
        }
    }

    // ── Download queue ──────────────────────────────────────────────────────────

    /// <summary>Takes the next queued track and marks it as downloading.</summary>
    public OfflineDownloadJob? TakeNext()
    {
        OfflineDownloadJob? job = null;
        Write((conn, _) =>
        {
            using (var cmd = Command(
                conn,
                "SELECT track_json, retry_count FROM offline_tracks WHERE state = 0 ORDER BY queued_order LIMIT 1;"))
            using (var reader = cmd.ExecuteReader())
            {
                if (reader.Read() &&
                    JsonSerializer.Deserialize(reader.GetString(0), StorageJsonContext.Default.Track) is { } track)
                {
                    job = new OfflineDownloadJob(track, reader.GetInt32(1));
                }
            }

            if (job is not null)
            {
                Execute(conn, "UPDATE offline_tracks SET state = 1 WHERE video_id = $id;", ("$id", job.Track.VideoId));
            }
        });
        return job;
    }

    /// <summary>
    /// Moves a finished download into place. Returns false (and discards it) if the track was
    /// removed while it downloaded.
    /// </summary>
    public bool Complete(string videoId, ResolvedAudioStream stream, string tempPath)
    {
        var profile = stream.Profile ?? throw new ArgumentException("The stream has no profile.", nameof(stream));

        // A unique name, so replacing a file that is still open never fails.
        var extension = stream.MimeType.Contains("webm", StringComparison.OrdinalIgnoreCase) ? ".webm" : ".m4a";
        var fileName = $"{Path.GetFileName(videoId)}_{stream.Itag}_{Guid.NewGuid():N}{extension}";
        var completed = false;
        try
        {
            Write((conn, files) =>
            {
                string? oldFile;
                using (var cmd = Command(
                    conn,
                    "SELECT COALESCE(file_name, '') FROM offline_tracks WHERE video_id = $id AND state = 1;",
                    ("$id", videoId)))
                {
                    oldFile = cmd.ExecuteScalar() as string;
                }

                if (oldFile is null)
                {
                    return;
                }

                File.Move(tempPath, AudioPath(fileName));
                Execute(
                    conn,
                    """
                    UPDATE offline_tracks SET state = 2, retry_count = 0, last_error = NULL,
                        file_name = $file, itag = $itag, mime_type = $mime, size_bytes = $size,
                        loudness_db = $loudness, bitrate_bps = $bitrate,
                        quality = $quality, codec = $codec, opus = $opus
                    WHERE video_id = $id;
                    """,
                    ("$id", videoId),
                    ("$file", fileName),
                    ("$itag", stream.Itag),
                    ("$mime", stream.MimeType),
                    ("$size", stream.ContentLength),
                    ("$loudness", stream.LoudnessDb),
                    ("$bitrate", stream.BitrateBps),
                    ("$quality", (int)profile.Quality),
                    ("$codec", (int)profile.Codec),
                    ("$opus", profile.IsOpusSupported ? 1 : 0));
                if (oldFile.Length > 0)
                {
                    files.Add(oldFile);
                }

                completed = true;
            });
        }
        catch
        {
            TryDelete(AudioPath(fileName));
            throw;
        }

        if (completed)
        {
            lock (_gate)
            {
                _rejected.Remove(videoId);
            }
        }

        return completed;
    }

    /// <summary>The download was interrupted, not failed: back to the end of the queue.</summary>
    public void Requeue(string videoId)
        => Write((conn, _) => Execute(
            conn,
            "UPDATE offline_tracks SET state = 0, queued_order = $order WHERE video_id = $id AND state = 1;",
            ("$id", videoId),
            ("$order", NextOrder(conn))));

    /// <summary>Counts a failed attempt; the track is retried until <paramref name="maxAttempts"/> is reached.</summary>
    public void ReportFailure(string videoId, string error, int maxAttempts)
        => Write((conn, _) => Execute(
            conn,
            """
            UPDATE offline_tracks SET
                retry_count = retry_count + 1,
                state = CASE WHEN retry_count + 1 >= $max THEN 3 ELSE 0 END,
                last_error = $error,
                queued_order = $order
            WHERE video_id = $id AND state = 1;
            """,
            ("$id", videoId),
            ("$max", maxAttempts),
            ("$error", error),
            ("$order", NextOrder(conn))));

    /// <summary>
    /// Startup cleanup, before any download starts: resumes interrupted downloads, downloads
    /// missing or damaged files again, and deletes files nothing refers to.
    /// </summary>
    public void Reconcile()
    {
        try
        {
            lock (_gate)
            {
                var knownAudio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var knownArt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var damaged = new List<string>();
                using var conn = _database.OpenConnection();
                Execute(conn, "UPDATE offline_tracks SET state = 0 WHERE state = 1;");

                using (var cmd = Command(conn, "SELECT video_id, file_name, size_bytes, state, track_json FROM offline_tracks;"))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (!reader.IsDBNull(1))
                        {
                            knownAudio.Add(reader.GetString(1));
                        }

                        if (reader.GetInt32(3) == (int)OfflineTrackState.Completed &&
                            (reader.IsDBNull(1) || !IsIntact(AudioPath(reader.GetString(1)), reader.GetInt64(2))))
                        {
                            damaged.Add(reader.GetString(0));
                        }

                        if (JsonSerializer.Deserialize(reader.GetString(4), StorageJsonContext.Default.Track)?.ThumbnailUrl is { Length: > 0 } url)
                        {
                            knownArt.Add(ArtworkFileName(url));
                        }
                    }
                }

                using (var cmd = Command(conn, "SELECT thumbnail_url FROM offline_playlists WHERE thumbnail_url IS NOT NULL;"))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        knownArt.Add(ArtworkFileName(reader.GetString(0)));
                    }
                }

                foreach (var videoId in damaged)
                {
                    Execute(conn, "UPDATE offline_tracks SET state = 0, retry_count = 0 WHERE video_id = $id;", ("$id", videoId));
                }

                DeleteUnknown(AudioDirectory, knownAudio);
                DeleteUnknown(_artDirectory, knownArt);
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("Offline", $"Reconcile failed: {ex.Message}");
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ── Artwork ─────────────────────────────────────────────────────────────────

    /// <summary>Artwork saved with an offline track. The normal artwork cache can evict its copy.</summary>
    public static string? FindArtwork(string url)
    {
        var path = Path.Combine(GetDefaultRoot(), "art", ArtworkFileName(url));
        return File.Exists(path) ? path : null;
    }

    public void SaveArtwork(string url, string sourcePath)
    {
        var target = Path.Combine(_artDirectory, ArtworkFileName(url));
        if (File.Exists(target))
        {
            return;
        }

        Directory.CreateDirectory(_artDirectory);
        var temp = $"{target}.{Guid.NewGuid():N}{TempExtension}";
        try
        {
            File.Copy(sourcePath, temp);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static string ArtworkFileName(string url)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant() + ".img";

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private void NotifyQueued() => WorkQueued?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Runs a write in one transaction. Files are only deleted after it commits, so a failed write
    /// never loses a file; one that's still open is removed by the next <see cref="Reconcile"/>.
    /// </summary>
    private void Write(Action<SqliteConnection, List<string>> action)
    {
        var filesToDelete = new List<string>();
        lock (_gate)
        {
            using var conn = _database.OpenConnection();
            Execute(conn, "BEGIN IMMEDIATE;");
            try
            {
                action(conn, filesToDelete);
                Execute(conn, "COMMIT;");
            }
            catch
            {
                try { Execute(conn, "ROLLBACK;"); } catch { }
                throw;
            }
        }

        foreach (var file in filesToDelete)
        {
            TryDelete(AudioPath(file));
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ReplaceItems(SqliteConnection conn, string browseId, IReadOnlyList<Track> tracks, List<string> files)
    {
        // Only tracks with a file get the grace period; there's no reason to download the others.
        var saved = new List<(string VideoId, long? MissingSince)>();
        using (var cmd = Command(
            conn,
            """
            SELECT i.video_id, i.missing_since_utc FROM offline_playlist_items i
            JOIN offline_tracks t ON t.video_id = i.video_id
            WHERE i.playlist_id = $id AND t.file_name IS NOT NULL ORDER BY i.position;
            """,
            ("$id", browseId)))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                saved.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt64(1)));
            }
        }

        Execute(conn, "DELETE FROM offline_playlist_items WHERE playlist_id = $id;", ("$id", browseId));
        var position = 0;
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in tracks)
        {
            if (present.Add(track.VideoId))
            {
                UpsertTrack(conn, track);
                InsertItem(track.VideoId, missingSince: null);
            }
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var (videoId, missingSince) in saved)
        {
            var since = missingSince ?? now;
            if (!present.Contains(videoId) && now - since < (long)MissingGracePeriod.TotalMilliseconds)
            {
                InsertItem(videoId, since);
            }
        }

        DeleteUnreferenced(conn, files);

        void InsertItem(string videoId, long? missingSince) => Execute(
            conn,
            """
            INSERT INTO offline_playlist_items (playlist_id, video_id, position, missing_since_utc)
            VALUES ($playlist, $video, $position, $missing);
            """,
            ("$playlist", browseId),
            ("$video", videoId),
            ("$position", position++),
            ("$missing", missingSince));
    }

    /// <summary>
    /// Adds the track, or refreshes its metadata. A greyed-out track isn't downloaded, but one
    /// that is already saved keeps its file; it's queued once it becomes available.
    /// </summary>
    private static void UpsertTrack(SqliteConnection conn, Track track)
    {
        var order = NextOrder(conn);
        Execute(
            conn,
            """
            INSERT INTO offline_tracks (video_id, track_json, state, added_order, queued_order)
            VALUES ($id, $json, $state, $order, $order)
            ON CONFLICT(video_id) DO UPDATE SET
                track_json = excluded.track_json,
                state = CASE WHEN state = 4 AND excluded.state = 0 THEN 0 ELSE state END;
            """,
            ("$id", track.VideoId),
            ("$json", JsonSerializer.Serialize(track, StorageJsonContext.Default.Track)),
            ("$state", (int)(track.IsAvailable ? OfflineTrackState.Queued : OfflineTrackState.Unavailable)),
            ("$order", order));
    }

    private static void DeleteUnreferenced(SqliteConnection conn, List<string> files)
    {
        const string Unreferenced =
            "is_manual_pin = 0 AND NOT EXISTS (SELECT 1 FROM offline_playlist_items i WHERE i.video_id = offline_tracks.video_id)";

        using (var cmd = Command(conn, $"SELECT file_name FROM offline_tracks WHERE file_name IS NOT NULL AND {Unreferenced};"))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                files.Add(reader.GetString(0));
            }
        }

        Execute(conn, $"DELETE FROM offline_tracks WHERE {Unreferenced};");
    }

    private static long NextOrder(SqliteConnection conn)
    {
        using var cmd = Command(conn, "SELECT COALESCE(MAX(MAX(added_order, queued_order)), 0) + 1 FROM offline_tracks;");
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private long Scalar(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var conn = _database.OpenConnection();
            using var cmd = Command(conn, sql, parameters);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    private static SqliteCommand Command(SqliteConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return cmd;
    }

    private static int Execute(SqliteConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = Command(conn, sql, parameters);
        return cmd.ExecuteNonQuery();
    }

    private string AudioPath(string fileName) => Path.Combine(AudioDirectory, Path.GetFileName(fileName));

    private static bool IsIntact(string path, long size)
    {
        var file = new FileInfo(path);
        return file.Exists && file.Length == size;
    }

    private static void DeleteUnknown(string directory, HashSet<string> known)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if (!known.Contains(Path.GetFileName(path)))
            {
                TryDelete(path);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("Offline", $"Could not delete a file: {ex.Message}");
        }
    }
}
