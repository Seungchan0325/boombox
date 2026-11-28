using System.Collections.Concurrent;

namespace Boombox.InnerTube;

/// <summary>
/// Bounded TTL in-memory cache for browse feeds and detail pages (TTL 5 min, max 16 entries).
/// Keeps RAM tiny while avoiding redundant network calls during Back/Forward navigation.
/// </summary>
public sealed class FeedMemoryCache
{
    private sealed record CacheEntry(object Value, DateTimeOffset ExpiresAtUtc, long LastTouchTicks);

    private readonly TimeSpan _ttl;
    private readonly int _maxEntries;
    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);

    public FeedMemoryCache(TimeSpan? ttl = null, int maxEntries = 16)
    {
        _ttl = ttl ?? TimeSpan.FromMinutes(5);
        _maxEntries = Math.Max(4, maxEntries);
    }

    public bool TryGet<T>(string key, out T? value) where T : class
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            if (entry.ExpiresAtUtc > DateTimeOffset.UtcNow && entry.Value is T typed)
            {
                _entries[key] = entry with { LastTouchTicks = DateTimeOffset.UtcNow.UtcTicks };
                value = typed;
                return true;
            }

            _entries.TryRemove(key, out _);
        }

        value = null;
        return false;
    }

    public void Set<T>(string key, T value) where T : class
    {
        var now = DateTimeOffset.UtcNow;
        _entries[key] = new CacheEntry(value, now + _ttl, now.UtcTicks);

        if (_entries.Count > _maxEntries)
        {
            var oldestKey = _entries
                .OrderBy(static kv => kv.Value.LastTouchTicks)
                .Select(static kv => kv.Key)
                .FirstOrDefault();

            if (oldestKey is not null)
            {
                _entries.TryRemove(oldestKey, out _);
            }
        }
    }

    public void InvalidatePrefix(string prefix)
    {
        foreach (var key in _entries.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _entries.TryRemove(key, out _);
            }
        }
    }

    public void Clear() => _entries.Clear();
}
