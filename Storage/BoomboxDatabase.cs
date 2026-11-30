using Microsoft.Data.Sqlite;

namespace Boombox.Storage;

/// <summary>
/// SQLite WAL database host with idempotent schema migrations matching docs/04-app-architecture.md.
/// Accepts an optional custom database path for deterministic unit testing.
/// </summary>
public sealed class BoomboxDatabase
{
    public const int CurrentSchemaVersion = 2;

    private readonly string _connectionString;
    private readonly Lock _initGate = new();
    private volatile bool _initialized;

    public string DatabasePath { get; }

    public BoomboxDatabase(string? databasePath = null)
    {
        DatabasePath = string.IsNullOrWhiteSpace(databasePath)
            ? AppDataPaths.GetDatabasePath()
            : databasePath;

        var dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,

            // Private cache (the default). Shared cache makes connections contend on table locks
            // (SQLITE_LOCKED), which busy_timeout does not wait on, and defeats WAL concurrency.
            Cache = SqliteCacheMode.Private
        }.ToString();
    }

    public SqliteConnection OpenConnection()
    {
        EnsureInitialized();
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        ApplyConnectionPragmas(conn);
        return conn;
    }

    public void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        lock (_initGate)
        {
            if (_initialized)
            {
                return;
            }

            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            // journal_mode is persistent in the database file: set it once, not per connection.
            using (var walCmd = conn.CreateCommand())
            {
                walCmd.CommandText = "PRAGMA journal_mode = WAL;";
                walCmd.ExecuteNonQuery();
            }

            ApplyConnectionPragmas(conn);
            RunMigrations(conn);
            _initialized = true;
        }
    }

    private static void ApplyConnectionPragmas(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA temp_store = MEMORY;
            PRAGMA cache_size = -4000;
            PRAGMA busy_timeout = 5000;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void RunMigrations(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        using (var createMeta = conn.CreateCommand())
        {
            createMeta.Transaction = tx;
            createMeta.CommandText = """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version INTEGER PRIMARY KEY,
                    applied_utc TEXT NOT NULL
                );
                """;
            createMeta.ExecuteNonQuery();
        }

        var currentVersion = 0;
        using (var verCmd = conn.CreateCommand())
        {
            verCmd.Transaction = tx;
            verCmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;";
            currentVersion = Convert.ToInt32(verCmd.ExecuteScalar());
        }

        if (currentVersion < 1)
        {
            using var v1 = conn.CreateCommand();
            v1.Transaction = tx;
            v1.CommandText = """
                CREATE TABLE IF NOT EXISTS tracks (
                    video_id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    artists_json TEXT NOT NULL,
                    album_title TEXT,
                    album_browse_id TEXT,
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    thumbnail_url TEXT,
                    loudness_db REAL,
                    is_liked INTEGER NOT NULL DEFAULT 0,
                    updated_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS offline_tracks (
                    video_id TEXT PRIMARY KEY,
                    file_path TEXT NOT NULL,
                    itag INTEGER NOT NULL,
                    mime_type TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL,
                    is_manual_pin INTEGER NOT NULL DEFAULT 0,
                    downloaded_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS offline_playlists (
                    playlist_id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    thumbnail_url TEXT,
                    auto_sync INTEGER NOT NULL DEFAULT 0,
                    last_synced_utc TEXT
                );

                CREATE TABLE IF NOT EXISTS offline_playlist_items (
                    playlist_id TEXT NOT NULL,
                    video_id TEXT NOT NULL,
                    position INTEGER NOT NULL,
                    PRIMARY KEY (playlist_id, video_id)
                );

                CREATE TABLE IF NOT EXISTS stream_cache (
                    video_id TEXT NOT NULL,
                    itag INTEGER NOT NULL,
                    file_path TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL,
                    is_complete INTEGER NOT NULL DEFAULT 0,
                    last_accessed_utc TEXT NOT NULL,
                    PRIMARY KEY (video_id, itag)
                );
                CREATE INDEX IF NOT EXISTS idx_stream_cache_lru
                    ON stream_cache (is_complete, last_accessed_utc);

                CREATE TABLE IF NOT EXISTS lyrics_cache (
                    video_id TEXT PRIMARY KEY,
                    source TEXT NOT NULL,
                    synced_lrc TEXT,
                    plain_text TEXT,
                    attribution TEXT,
                    expires_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS playback_state (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    current_video_id TEXT,
                    position_ms INTEGER NOT NULL DEFAULT 0,
                    volume REAL NOT NULL DEFAULT 0.8,
                    is_muted INTEGER NOT NULL DEFAULT 0,
                    is_shuffle INTEGER NOT NULL DEFAULT 0,
                    repeat_mode INTEGER NOT NULL DEFAULT 0,
                    current_index INTEGER NOT NULL DEFAULT -1,
                    queue_json TEXT NOT NULL DEFAULT '[]',
                    updated_utc TEXT NOT NULL
                );

                INSERT OR IGNORE INTO schema_migrations (version, applied_utc)
                VALUES (1, $utc);
                """;
            v1.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
            v1.ExecuteNonQuery();
        }

        if (currentVersion < 2)
        {
            // Nothing wrote to stream_cache before v2, so it can be recreated with the final columns.
            // An empty profile means "don't reuse" (the file only waits for eviction).
            using var v2 = conn.CreateCommand();
            v2.Transaction = tx;
            v2.CommandText = """
                DROP TABLE IF EXISTS stream_cache;
                CREATE TABLE stream_cache (
                    video_id TEXT NOT NULL,
                    itag INTEGER NOT NULL,
                    profile TEXT NOT NULL,
                    mime_type TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL,
                    loudness_db REAL,
                    bitrate_bps INTEGER,
                    last_accessed_utc INTEGER NOT NULL,
                    PRIMARY KEY (video_id, itag)
                );
                CREATE INDEX idx_stream_cache_lru ON stream_cache (last_accessed_utc);

                INSERT OR IGNORE INTO schema_migrations (version, applied_utc)
                VALUES (2, $utc);
                """;
            v2.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
            v2.ExecuteNonQuery();
        }

        tx.Commit();
    }
}
