using System.Globalization;
using Boombox.Core.Models;
using Boombox.InnerTube.Lyrics;

namespace Boombox.Storage;

/// <summary>A lyrics_cache row. <see cref="Source"/> <c>none</c> is a negative-cache entry.</summary>
public sealed record CachedLyrics(
    string VideoId,
    string Source,
    string? SyncedLrc,
    string? PlainText,
    string? Attribution,
    DateTimeOffset ExpiresUtc)
{
    public bool IsExpired(DateTimeOffset nowUtc) => nowUtc >= ExpiresUtc;

    /// <summary>The document to show, or null for "no lyrics" (negative cache).</summary>
    public LyricsDocument? ToDocument()
    {
        if (Source == LyricsSource.None)
        {
            return null;
        }

        return new LyricsDocument(VideoId, Source, LrcParser.Parse(SyncedLrc), PlainText, Attribution);
    }
}

/// <summary>SQLite <c>lyrics_cache</c> (video_id primary key) with the TTLs from <see cref="LyricsSource.GetTimeToLive"/>.</summary>
public sealed class LyricsCacheRepository
{
    private readonly BoomboxDatabase _database;

    public LyricsCacheRepository(BoomboxDatabase database)
    {
        _database = database;
    }

    public CachedLyrics? TryGet(string videoId)
    {
        try
        {
            using var conn = _database.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT source, synced_lrc, plain_text, attribution, expires_utc
                FROM lyrics_cache
                WHERE video_id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", videoId);

            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            var expires = DateTimeOffset.TryParse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : DateTimeOffset.MinValue;

            return new CachedLyrics(
                videoId,
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                expires);
        }
        catch (Exception ex)
        {
            Core.DiagLog.Write("Lyrics", $"Cache read failed: {ex.Message}");
            return null;
        }
    }

    public CachedLyrics Save(string videoId, string source, string? syncedLrc, string? plainText, string? attribution, DateTimeOffset nowUtc)
    {
        var entry = new CachedLyrics(videoId, source, syncedLrc, plainText, attribution, nowUtc + LyricsSource.GetTimeToLive(source));
        try
        {
            using var conn = _database.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO lyrics_cache (video_id, source, synced_lrc, plain_text, attribution, expires_utc)
                VALUES ($id, $source, $synced, $plain, $attribution, $expires)
                ON CONFLICT(video_id) DO UPDATE SET
                    source = excluded.source,
                    synced_lrc = excluded.synced_lrc,
                    plain_text = excluded.plain_text,
                    attribution = excluded.attribution,
                    expires_utc = excluded.expires_utc;
                """;
            cmd.Parameters.AddWithValue("$id", videoId);
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$synced", (object?)syncedLrc ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$plain", (object?)plainText ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$attribution", (object?)attribution ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$expires", entry.ExpiresUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            Core.DiagLog.Write("Lyrics", $"Cache write failed: {ex.Message}");
        }

        return entry;
    }

    /// <summary>Drops a cached "no lyrics" result so the next request asks the providers again.</summary>
    public void Remove(string videoId)
    {
        try
        {
            using var conn = _database.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM lyrics_cache WHERE video_id = $id;";
            cmd.Parameters.AddWithValue("$id", videoId);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            Core.DiagLog.Write("Lyrics", $"Cache delete failed: {ex.Message}");
        }
    }
}
