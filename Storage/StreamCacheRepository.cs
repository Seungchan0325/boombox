using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace Boombox.Storage;

/// <summary>
/// Smart stream cache (Tier 2): fully downloaded audio files under <c>LocalCache\streams</c>, indexed by
/// SQLite <c>stream_cache</c> and kept under the user's size limit by least-recently-played eviction.
/// </summary>
/// <remarks>
/// A file is only reused for the <see cref="StreamProfile"/> it was resolved for, so lowering and then
/// raising the quality setting never replays the lower-quality file. Cache problems are logged and
/// reported as a miss; they never stop playback.
/// </remarks>
public sealed class StreamCacheRepository : ICacheStore
{
    // Same pattern as the streaming temp files, so the startup sweep also removes copies cut short by a crash.
    private const string TempPrefix = "active_commit_";
    private const string TempExtension = ".part";
    private const double EvictionTargetRatio = 0.85;

    private readonly BoomboxDatabase _database;
    private readonly string _directory;
    private readonly Func<long> _maxBytes;
    private readonly Lock _gate = new();

    // Entries found unusable in this run. Guards against replaying a broken file forever when the
    // index can't be updated (e.g. the disk is full).
    private readonly HashSet<(string VideoId, int Itag)> _rejected = [];

    public StreamCacheRepository(BoomboxDatabase database, SettingsStore settings)
        : this(database, () => settings.Current.SmartCacheMaxBytes)
    {
    }

    public StreamCacheRepository(BoomboxDatabase database, Func<long> maxBytes, string? directory = null)
    {
        _database = database;
        _maxBytes = maxBytes;
        _directory = directory ?? GetDefaultDirectory();
    }

    /// <summary>Set by the playback engine: files of playing or pre-warmed tracks are never deleted.</summary>
    public Func<string, bool>? IsInUse { get; set; }

    public event EventHandler? Changed;

    public static string GetDefaultDirectory()
        => Path.Combine(AppDataPaths.GetLocalCacheFolderPath(), "streams");

    public ResolvedAudioStream? TryGet(string videoId, StreamProfile profile)
    {
        try
        {
            lock (_gate)
            {
                using var conn = _database.OpenConnection();
                int itag;
                string fileName;
                long sizeBytes;
                ResolvedAudioStream stream;

                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT itag, mime_type, file_name, size_bytes, loudness_db, bitrate_bps
                        FROM stream_cache
                        WHERE video_id = $id AND profile = $profile
                        LIMIT 1;
                        """;
                    cmd.Parameters.AddWithValue("$id", videoId);
                    cmd.Parameters.AddWithValue("$profile", profile.Key);
                    using var reader = cmd.ExecuteReader();
                    if (!reader.Read())
                    {
                        return null;
                    }

                    itag = reader.GetInt32(0);
                    fileName = reader.GetString(2);
                    sizeBytes = reader.GetInt64(3);
                    stream = new ResolvedAudioStream(
                        VideoId: videoId,
                        Itag: itag,
                        MimeType: reader.GetString(1),
                        ContentLength: sizeBytes,
                        Source: new LocalFileStreamSource(GetFilePath(fileName)),
                        ExpiresAtUtc: DateTimeOffset.MaxValue,
                        LoudnessDb: reader.IsDBNull(4) ? null : reader.GetDouble(4),
                        BitrateBps: reader.IsDBNull(5) ? null : reader.GetInt32(5),
                        Profile: profile);
                }

                if (_rejected.Contains((videoId, itag)))
                {
                    return null;
                }

                var file = new FileInfo(GetFilePath(fileName));
                if (!file.Exists || file.Length != sizeBytes)
                {
                    // Removed by Storage Sense, or damaged: forget it and stream again.
                    DeleteEntryLocked(conn, videoId, itag, fileName);
                    return null;
                }

                using (var touch = conn.CreateCommand())
                {
                    touch.CommandText = "UPDATE stream_cache SET last_accessed_utc = $now WHERE video_id = $id AND itag = $itag;";
                    touch.Parameters.AddWithValue("$now", NextAccessStampLocked(conn));
                    touch.Parameters.AddWithValue("$id", videoId);
                    touch.Parameters.AddWithValue("$itag", itag);
                    touch.ExecuteNonQuery();
                }

                return stream;
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("Cache", $"Lookup failed for {videoId}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Stores a complete stream. <paramref name="writeContent"/> fills a temp file, which is then
    /// renamed into place, so a half-written file is never visible to <see cref="TryGet"/>.
    /// </summary>
    public async Task<bool> CommitAsync(ResolvedAudioStream stream, Func<SafeFileHandle, Task> writeContent)
    {
        if (stream.Profile is not { } profile ||
            stream.ContentLength <= 0 ||
            stream.ContentLength > _maxBytes() ||
            !IsSafeId(stream.VideoId))
        {
            return false;
        }

        // An Invalidate that lands while the file is being copied (it failed to play meanwhile)
        // must win over this commit, which would otherwise store it and clear the rejection.
        var key = (stream.VideoId, stream.Itag);
        bool rejectedAtStart;
        lock (_gate)
        {
            rejectedAtStart = _rejected.Contains(key);
        }

        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(_directory);
            tempPath = GetFilePath($"{TempPrefix}{Guid.NewGuid():N}{TempExtension}");
            using (var handle = File.OpenHandle(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                FileOptions.Asynchronous))
            {
                await writeContent(handle).ConfigureAwait(false);
                if (RandomAccess.GetLength(handle) != stream.ContentLength)
                {
                    throw new IOException("The copied stream has an unexpected length.");
                }
            }

            lock (_gate)
            {
                if (!rejectedAtStart && _rejected.Contains(key))
                {
                    DiagLog.Write("Cache", $"Not storing {stream.VideoId} itag={stream.Itag}: invalidated while it was copied");
                    return false;
                }

                var fileName = $"{stream.VideoId}_{stream.Itag}{GetExtension(stream.MimeType)}";
                using var conn = _database.OpenConnection();
                File.Move(tempPath, GetFilePath(fileName), overwrite: true);
                UpsertLocked(conn, stream, profile, fileName);
                _rejected.Remove((stream.VideoId, stream.Itag));
                EvictLocked(conn);
            }

            DiagLog.Write("Cache", $"Stored {stream.VideoId} itag={stream.Itag} ({stream.ContentLength} bytes, {profile.Key})");
            Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            DiagLog.Write("Cache", $"Could not store {stream.VideoId}: {ex.Message}");
            return false;
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    /// <summary>Stops reusing an entry that failed to play. Its file goes too, unless it's still open.</summary>
    public void Invalidate(string videoId, int itag)
    {
        lock (_gate)
        {
            _rejected.Add((videoId, itag));
            ExecuteForEntryLocked(videoId, itag, (conn, fileName) =>
            {
                ClearProfileLocked(conn, videoId, itag);
                DeleteEntryLocked(conn, videoId, itag, fileName);
            });
        }

        DiagLog.Write("Cache", $"Invalidated {videoId} itag={itag}");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// A better format is available: the next play streams it. The (valid, possibly playing) file
    /// stays until eviction.
    /// </summary>
    public void MarkStale(string videoId, int itag)
    {
        lock (_gate)
        {
            ExecuteForEntryLocked(videoId, itag, (conn, _) => ClearProfileLocked(conn, videoId, itag));
        }

        DiagLog.Write("Cache", $"Superseded {videoId} itag={itag}");
    }

    /// <summary>Applies a lowered size limit right away.</summary>
    public Task TrimAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => RunMaintenance(EvictLocked, "Trim"), cancellationToken);

    /// <summary>Startup cleanup: drops rows without a file and files without a row.</summary>
    public void Reconcile()
        => RunMaintenance(ReconcileLocked, "Reconcile");

    public Task<long> GetTotalSizeBytesAsync(CancellationToken cancellationToken = default)
        => Task.Run(
            () =>
            {
                try
                {
                    lock (_gate)
                    {
                        using var conn = _database.OpenConnection();
                        return GetTotalSizeLocked(conn);
                    }
                }
                catch (Exception ex)
                {
                    DiagLog.Write("Cache", $"Size query failed: {ex.Message}");
                    return 0L;
                }
            },
            cancellationToken);

    /// <summary>Deletes every cached file except those in use.</summary>
    public Task ClearSmartCacheAsync(CancellationToken cancellationToken = default)
        => Task.Run(
            () => RunMaintenance(
                conn =>
                {
                    foreach (var entry in ReadEntriesLocked(conn))
                    {
                        if (IsInUse?.Invoke(entry.VideoId) != true)
                        {
                            DeleteEntryLocked(conn, entry.VideoId, entry.Itag, entry.FileName);
                        }
                    }
                },
                "Clear"),
            cancellationToken);

    private void RunMaintenance(Action<SqliteConnection> action, string name)
    {
        try
        {
            lock (_gate)
            {
                using var conn = _database.OpenConnection();
                action(conn);
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("Cache", $"{name} failed: {ex.Message}");
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void EvictLocked(SqliteConnection conn)
    {
        var limit = _maxBytes();
        var total = GetTotalSizeLocked(conn);
        if (total <= limit)
        {
            return;
        }

        // Go below the limit so the next few tracks don't each trigger another eviction.
        var target = (long)(limit * EvictionTargetRatio);
        foreach (var entry in ReadEntriesLocked(conn))
        {
            if (total <= target)
            {
                break;
            }

            if (IsInUse?.Invoke(entry.VideoId) != true &&
                DeleteEntryLocked(conn, entry.VideoId, entry.Itag, entry.FileName))
            {
                total -= entry.SizeBytes;
                DiagLog.Write("Cache", $"Evicted {entry.VideoId} itag={entry.Itag}");
            }
        }
    }

    private void ReconcileLocked(SqliteConnection conn)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in ReadEntriesLocked(conn))
        {
            if (File.Exists(GetFilePath(entry.FileName)))
            {
                known.Add(entry.FileName);
            }
            else
            {
                DeleteEntryLocked(conn, entry.VideoId, entry.Itag, entry.FileName);
            }
        }

        if (Directory.Exists(_directory))
        {
            foreach (var path in Directory.EnumerateFiles(_directory))
            {
                // .part files belong to open streams (and their own startup sweep).
                if (!path.EndsWith(TempExtension, StringComparison.OrdinalIgnoreCase) &&
                    !known.Contains(Path.GetFileName(path)))
                {
                    TryDeleteFile(path);
                }
            }
        }

        EvictLocked(conn);
    }

    private void ExecuteForEntryLocked(string videoId, int itag, Action<SqliteConnection, string> action)
    {
        try
        {
            using var conn = _database.OpenConnection();
            string? fileName;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT file_name FROM stream_cache WHERE video_id = $id AND itag = $itag;";
                cmd.Parameters.AddWithValue("$id", videoId);
                cmd.Parameters.AddWithValue("$itag", itag);
                fileName = cmd.ExecuteScalar() as string;
            }

            if (fileName is not null)
            {
                action(conn, fileName);
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("Cache", $"Update failed for {videoId}: {ex.Message}");
        }
    }

    private static void UpsertLocked(SqliteConnection conn, ResolvedAudioStream stream, StreamProfile profile, string fileName)
    {
        using var tx = conn.BeginTransaction();

        // One entry per profile: this file replaces whatever the profile used before.
        using (var clear = conn.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "UPDATE stream_cache SET profile = '' WHERE video_id = $id AND profile = $profile;";
            clear.Parameters.AddWithValue("$id", stream.VideoId);
            clear.Parameters.AddWithValue("$profile", profile.Key);
            clear.ExecuteNonQuery();
        }

        var stamp = NextAccessStampLocked(conn, tx);
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO stream_cache
                    (video_id, itag, profile, mime_type, file_name, size_bytes, loudness_db, bitrate_bps, last_accessed_utc)
                VALUES ($id, $itag, $profile, $mime, $file, $size, $loudness, $bitrate, $now)
                ON CONFLICT(video_id, itag) DO UPDATE SET
                    profile = excluded.profile,
                    mime_type = excluded.mime_type,
                    file_name = excluded.file_name,
                    size_bytes = excluded.size_bytes,
                    loudness_db = excluded.loudness_db,
                    bitrate_bps = excluded.bitrate_bps,
                    last_accessed_utc = excluded.last_accessed_utc;
                """;
            cmd.Parameters.AddWithValue("$id", stream.VideoId);
            cmd.Parameters.AddWithValue("$itag", stream.Itag);
            cmd.Parameters.AddWithValue("$profile", profile.Key);
            cmd.Parameters.AddWithValue("$mime", stream.MimeType);
            cmd.Parameters.AddWithValue("$file", fileName);
            cmd.Parameters.AddWithValue("$size", stream.ContentLength);
            cmd.Parameters.AddWithValue("$loudness", (object?)stream.LoudnessDb ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$bitrate", (object?)stream.BitrateBps ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", stamp);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    /// <summary>Current time in ms, but always after every stored stamp, so the LRU order survives clock changes.</summary>
    private static long NextAccessStampLocked(SqliteConnection conn, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(last_accessed_utc), 0) FROM stream_cache;";
        return Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Convert.ToInt64(cmd.ExecuteScalar()) + 1);
    }

    private static void ClearProfileLocked(SqliteConnection conn, string videoId, int itag)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE stream_cache SET profile = '' WHERE video_id = $id AND itag = $itag;";
        cmd.Parameters.AddWithValue("$id", videoId);
        cmd.Parameters.AddWithValue("$itag", itag);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Deletes the file, then its row. A file that can't be deleted yet keeps its row, so it still counts.</summary>
    private bool DeleteEntryLocked(SqliteConnection conn, string videoId, int itag, string fileName)
    {
        if (!TryDeleteFile(GetFilePath(fileName)))
        {
            return false;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM stream_cache WHERE video_id = $id AND itag = $itag;";
        cmd.Parameters.AddWithValue("$id", videoId);
        cmd.Parameters.AddWithValue("$itag", itag);
        cmd.ExecuteNonQuery();
        return true;
    }

    private static long GetTotalSizeLocked(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(size_bytes), 0) FROM stream_cache;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>All entries, least recently played first.</summary>
    private static List<(string VideoId, int Itag, string FileName, long SizeBytes)> ReadEntriesLocked(SqliteConnection conn)
    {
        var entries = new List<(string, int, string, long)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT video_id, itag, file_name, size_bytes FROM stream_cache ORDER BY last_accessed_utc ASC;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            entries.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt64(3)));
        }

        return entries;
    }

    private string GetFilePath(string fileName) => Path.Combine(_directory, Path.GetFileName(fileName));

    // Media Foundation picks the container parser for a StorageFile by its extension.
    private static string GetExtension(string mimeType)
        => mimeType.Contains("webm", StringComparison.OrdinalIgnoreCase) ? ".webm" : ".m4a";

    /// <summary>Video ids become file names, so only YouTube's id alphabet is accepted.</summary>
    private static bool IsSafeId(string videoId)
        => videoId.Length is > 0 and <= 64 && videoId.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <returns>True when the file is gone (including when it never existed).</returns>
    private static bool TryDeleteFile(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                File.Delete(path);
            }

            return true;
        }
        catch (Exception ex)
        {
            DiagLog.Write("Cache", $"Could not delete a cache file: {ex.Message}");
            return false;
        }
    }
}
