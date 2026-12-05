using Boombox.Core.Models;

namespace Boombox.Playback;

/// <summary>
/// Pure, WinRT-free queue ordering engine supporting Shuffle, Repeat (Off/All/One),
/// EnqueueNext/Last, drag-reorder Move, RemoveAt, and previous/next navigation rules.
/// </summary>
public sealed class QueueOrderState
{
    /// <summary>
    /// The radio that continues an album or playlist: "RDAMPL" + its playlist id (without the
    /// "VL" browse prefix). Null when the id isn't known.
    /// </summary>
    public static string? CollectionRadioId(string? playlistId)
    {
        var id = playlistId?.Trim() ?? string.Empty;
        if (id.StartsWith("VL", StringComparison.Ordinal))
        {
            id = id[2..];
        }

        return id.Length > 0 ? $"RDAMPL{id}" : null;
    }

    /// <summary>
    /// Same queue item (not just an equal record: a playlist can hold the same song twice, and
    /// Repeat All's wrap-around next item is a different entry than one added at the end).
    /// </summary>
    public static bool IsSameQueueEntry(Track? a, Track? b) => ReferenceEquals(a, b);

    /// <summary>
    /// Leaves greyed-out (unavailable) rows out of a list about to be queued.
    /// <paramref name="pickedIndex"/> is the row the user picked to start with: when that row can't
    /// be played nothing is queued (false). Null means "play all" / shuffle, which start with the
    /// first playable row whatever the first row is. False also when no row can be played.
    /// </summary>
    public static bool TrySelectPlayable(
        IReadOnlyList<Track> tracks,
        int? pickedIndex,
        out IReadOnlyList<Track> playable,
        out int startIndex)
    {
        playable = [];
        startIndex = 0;
        Track? picked = null;
        if (pickedIndex is int index && index >= 0 && index < tracks.Count)
        {
            picked = tracks[index];
            if (!picked.IsAvailable)
            {
                return false;
            }
        }

        if (tracks.All(static t => t.IsAvailable))
        {
            playable = tracks;
            startIndex = picked is null ? 0 : pickedIndex!.Value;
            return tracks.Count > 0;
        }

        var list = new List<Track>(tracks.Count);
        for (var i = 0; i < tracks.Count; i++)
        {
            if (tracks[i].IsAvailable)
            {
                if (i == pickedIndex)
                {
                    startIndex = list.Count;
                }

                list.Add(tracks[i]);
            }
        }

        playable = list;
        return list.Count > 0;
    }

    private readonly List<Track> _items = [];
    private List<Track>? _unshuffledSnapshot;
    private int _currentIndex = -1;
    private bool _isShuffleEnabled;
    private RepeatMode _repeatMode = RepeatMode.Off;

    public IReadOnlyList<Track> Items => _items;
    public int CurrentIndex => _currentIndex;
    public bool IsShuffleEnabled => _isShuffleEnabled;
    public RepeatMode RepeatMode => _repeatMode;

    public Track? CurrentTrack => _currentIndex >= 0 && _currentIndex < _items.Count
        ? _items[_currentIndex]
        : null;

    public Track? NextTrack
    {
        get
        {
            if (_items.Count == 0 || _currentIndex < 0)
            {
                return null;
            }

            if (_repeatMode == RepeatMode.One)
            {
                return _items[_currentIndex];
            }

            if (_currentIndex + 1 < _items.Count)
            {
                return _items[_currentIndex + 1];
            }

            return _repeatMode == RepeatMode.All ? _items[0] : null;
        }
    }

    public bool CanGoPrevious => _items.Count > 0 && (_currentIndex > 0 || _repeatMode == RepeatMode.All || _currentIndex == 0);
    public bool CanGoNext => _items.Count > 0 && (_currentIndex + 1 < _items.Count || _repeatMode == RepeatMode.All);

    public void SetQueue(IReadOnlyList<Track> tracks, int startIndex = 0)
    {
        _items.Clear();
        _unshuffledSnapshot = null;

        if (tracks.Count == 0)
        {
            _currentIndex = -1;
            return;
        }

        _items.AddRange(tracks);
        _currentIndex = Math.Clamp(startIndex, 0, _items.Count - 1);

        if (_isShuffleEnabled && _items.Count > 1)
        {
            ApplyShuffleKeepingCurrentAnchored();
        }
    }

    public void RestoreState(
        IReadOnlyList<Track> tracks,
        int currentIndex,
        bool isShuffleEnabled,
        RepeatMode repeatMode)
    {
        _items.Clear();
        _unshuffledSnapshot = null;
        _items.AddRange(tracks);
        _currentIndex = tracks.Count > 0 ? Math.Clamp(currentIndex, 0, tracks.Count - 1) : -1;
        _isShuffleEnabled = isShuffleEnabled;
        _repeatMode = repeatMode;
    }

    public void EnqueueNext(Track track)
    {
        if (_items.Count == 0 || _currentIndex < 0)
        {
            _items.Add(track);
            _currentIndex = 0;
            return;
        }

        var insertIndex = Math.Min(_currentIndex + 1, _items.Count);
        _items.Insert(insertIndex, track);
        _unshuffledSnapshot?.Add(track);
    }

    /// <summary>
    /// Inserts <paramref name="tracks"/> right after the current track, keeping their order. Into an
    /// empty queue they become the queue, starting at the first one (inserting them one by one with
    /// <see cref="EnqueueNext"/> would make whichever came first the current track).
    /// Returns true when the queue was empty, i.e. the caller has to start the first track.
    /// </summary>
    public bool EnqueueNextRange(IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0)
        {
            return false;
        }

        if (_items.Count == 0 || _currentIndex < 0)
        {
            _items.InsertRange(0, tracks);
            _currentIndex = 0;
            _unshuffledSnapshot?.InsertRange(0, tracks);
            return true;
        }

        _items.InsertRange(Math.Min(_currentIndex + 1, _items.Count), tracks);
        _unshuffledSnapshot?.AddRange(tracks);
        return false;
    }

    /// <summary>
    /// Adds <paramref name="tracks"/> at the end, keeping their order. Returns true when the queue was
    /// empty, i.e. the caller has to start the first one.
    /// </summary>
    public bool EnqueueLastRange(IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0)
        {
            return false;
        }

        var wasEmpty = _items.Count == 0 || _currentIndex < 0;
        _items.AddRange(tracks);
        _unshuffledSnapshot?.AddRange(tracks);
        if (_currentIndex < 0)
        {
            _currentIndex = 0;
        }

        return wasEmpty;
    }

    public void EnqueueLast(Track track)
    {
        _items.Add(track);
        _unshuffledSnapshot?.Add(track);
        if (_currentIndex < 0)
        {
            _currentIndex = 0;
        }
    }

    /// <summary>
    /// Replaces everything after the current track (a queue chip picks a different radio).
    /// Returns how many tracks were added.
    /// </summary>
    public int ReplaceUpcoming(IEnumerable<Track> tracks, Random? random = null)
    {
        if (_currentIndex < 0)
        {
            return AppendUnique(tracks, random);
        }

        _items.RemoveRange(_currentIndex + 1, _items.Count - _currentIndex - 1);
        if (_unshuffledSnapshot is not null)
        {
            _unshuffledSnapshot = [.. _items];
        }

        return AppendUnique(tracks, random);
    }

    public int AppendUnique(IEnumerable<Track> tracks, Random? random = null)
    {
        var existing = new HashSet<string>(_items.Select(static t => t.VideoId), StringComparer.Ordinal);
        var fresh = new List<Track>();
        foreach (var track in tracks)
        {
            if (existing.Add(track.VideoId))
            {
                fresh.Add(track);
            }
        }

        // With shuffle on, appended tracks (e.g. radio) are shuffled too; the unshuffled
        // snapshot keeps their original order for when shuffle is turned off.
        _unshuffledSnapshot?.AddRange(fresh);
        if (_isShuffleEnabled && fresh.Count > 1)
        {
            (random ?? Random.Shared).Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(fresh));
        }

        _items.AddRange(fresh);
        var added = fresh.Count;

        if (_currentIndex < 0 && _items.Count > 0)
        {
            _currentIndex = 0;
        }

        return added;
    }

    /// <summary>
    /// Adds the rest of an album or playlist that was still loading when it started playing.
    /// Unlike <see cref="AppendUnique"/> nothing is dropped (playlists can repeat a song). With
    /// <paramref name="scatter"/> (shuffle play) or shuffle on, each track goes to a random place
    /// among the upcoming ones, so the whole collection ends up uniformly shuffled; otherwise they
    /// keep their order at the end.
    /// </summary>
    public int AppendCollectionRest(IReadOnlyList<Track> tracks, bool scatter, Random? random = null)
    {
        if (tracks.Count == 0)
        {
            return 0;
        }

        _unshuffledSnapshot?.AddRange(tracks);
        if (scatter || _isShuffleEnabled)
        {
            var rng = random ?? Random.Shared;
            var firstUpcoming = _currentIndex < 0 ? 0 : _currentIndex + 1;
            foreach (var track in tracks)
            {
                _items.Insert(rng.Next(firstUpcoming, _items.Count + 1), track);
            }
        }
        else
        {
            _items.AddRange(tracks);
        }

        if (_currentIndex < 0)
        {
            _currentIndex = 0;
        }

        return tracks.Count;
    }

    public bool Move(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= _items.Count ||
            newIndex < 0 || newIndex >= _items.Count ||
            oldIndex == newIndex)
        {
            return false;
        }

        var item = _items[oldIndex];
        _items.RemoveAt(oldIndex);
        _items.Insert(newIndex, item);

        if (_currentIndex == oldIndex)
        {
            _currentIndex = newIndex;
        }
        else if (oldIndex < _currentIndex && newIndex >= _currentIndex)
        {
            _currentIndex--;
        }
        else if (oldIndex > _currentIndex && newIndex <= _currentIndex)
        {
            _currentIndex++;
        }

        return true;
    }

    public bool RemoveAt(int index, out bool removedCurrent)
    {
        removedCurrent = false;
        if (index < 0 || index >= _items.Count)
        {
            return false;
        }

        var removed = _items[index];
        _items.RemoveAt(index);

        // Remove only one copy: the same track can be queued more than once (EnqueueNext/Last),
        // and the other copies must survive turning shuffle off.
        var snapshotIndex = _unshuffledSnapshot?.FindIndex(t => string.Equals(t.VideoId, removed.VideoId, StringComparison.Ordinal)) ?? -1;
        if (snapshotIndex >= 0)
        {
            _unshuffledSnapshot!.RemoveAt(snapshotIndex);
        }

        if (_items.Count == 0)
        {
            removedCurrent = _currentIndex == index;
            _currentIndex = -1;
            // Same as Clear(): an empty queue has no order to restore. A leftover snapshot would
            // replace tracks enqueued later (EnqueueNext on an empty queue does not record them).
            _unshuffledSnapshot = null;
            return true;
        }

        if (index < _currentIndex)
        {
            _currentIndex--;
        }
        else if (index == _currentIndex)
        {
            removedCurrent = true;
            _currentIndex = Math.Min(_currentIndex, _items.Count - 1);
        }

        return true;
    }

    public void Clear()
    {
        _items.Clear();
        _unshuffledSnapshot = null;
        _currentIndex = -1;
    }

    public bool TrySelectIndex(int index)
    {
        if (index < 0 || index >= _items.Count)
        {
            return false;
        }

        _currentIndex = index;
        return true;
    }

    public bool TryAdvance(bool fromTrackEnded, out int nextIndex)
    {
        nextIndex = -1;
        if (_items.Count == 0)
        {
            return false;
        }

        if (fromTrackEnded && _repeatMode == RepeatMode.One && _currentIndex >= 0)
        {
            nextIndex = _currentIndex;
            return true;
        }

        if (_currentIndex + 1 < _items.Count)
        {
            _currentIndex++;
            nextIndex = _currentIndex;
            return true;
        }

        if (_repeatMode == RepeatMode.All)
        {
            _currentIndex = 0;
            nextIndex = 0;
            return true;
        }

        return false;
    }

    public bool TryGoPrevious(TimeSpan currentPosition, out int targetIndex, out bool restartCurrentOnly)
    {
        targetIndex = _currentIndex;
        restartCurrentOnly = false;

        if (_items.Count == 0 || _currentIndex < 0)
        {
            return false;
        }

        if (currentPosition >= TimeSpan.FromSeconds(3))
        {
            restartCurrentOnly = true;
            return true;
        }

        if (_currentIndex > 0)
        {
            _currentIndex--;
            targetIndex = _currentIndex;
            return true;
        }

        if (_repeatMode == RepeatMode.All)
        {
            _currentIndex = _items.Count - 1;
            targetIndex = _currentIndex;
            return true;
        }

        restartCurrentOnly = true;
        return true;
    }

    public void SetShuffle(bool enabled, Random? random = null)
    {
        if (_isShuffleEnabled == enabled)
        {
            return;
        }

        _isShuffleEnabled = enabled;
        if (_items.Count <= 1)
        {
            // Nothing to reorder yet, but keep the original order so tracks appended later
            // (shuffled on arrival) can be put back in order when shuffle is turned off.
            _unshuffledSnapshot = enabled ? [.. _items] : null;
            return;
        }

        if (enabled)
        {
            ApplyShuffleKeepingCurrentAnchored(random);
        }
        else if (_unshuffledSnapshot is { Count: > 0 })
        {
            var activeId = CurrentTrack?.VideoId;
            _items.Clear();
            _items.AddRange(_unshuffledSnapshot);
            _unshuffledSnapshot = null;

            if (!string.IsNullOrWhiteSpace(activeId))
            {
                var foundIdx = _items.FindIndex(t => string.Equals(t.VideoId, activeId, StringComparison.Ordinal));
                _currentIndex = foundIdx >= 0 ? foundIdx : Math.Clamp(_currentIndex, 0, _items.Count - 1);
            }
        }
    }

    public RepeatMode CycleRepeatMode()
    {
        _repeatMode = _repeatMode switch
        {
            RepeatMode.Off => RepeatMode.All,
            RepeatMode.All => RepeatMode.One,
            _ => RepeatMode.Off
        };
        return _repeatMode;
    }

    /// <summary>
    /// Fills in the duration of queue items for <paramref name="videoId"/> that don't have one yet
    /// (e.g. tracks queued from home cards, whose feed data carries no length). Known durations are
    /// left untouched. Returns true when any item changed, so the caller can persist the queue.
    /// </summary>
    public bool UpdateMissingTrackDuration(string videoId, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return false;
        }

        var changed = false;
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].VideoId, videoId, StringComparison.Ordinal) && _items[i].Duration <= TimeSpan.Zero)
            {
                _items[i] = _items[i] with { Duration = duration };
                changed = true;
            }
        }

        if (_unshuffledSnapshot is not null)
        {
            for (var i = 0; i < _unshuffledSnapshot.Count; i++)
            {
                if (string.Equals(_unshuffledSnapshot[i].VideoId, videoId, StringComparison.Ordinal) &&
                    _unshuffledSnapshot[i].Duration <= TimeSpan.Zero)
                {
                    _unshuffledSnapshot[i] = _unshuffledSnapshot[i] with { Duration = duration };
                }
            }
        }

        return changed;
    }

    public bool UpdateTrackLikeState(string videoId, bool isLiked)
    {
        var changed = false;
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].VideoId, videoId, StringComparison.Ordinal) && _items[i].IsLiked != isLiked)
            {
                _items[i] = _items[i] with { IsLiked = isLiked };
                changed = true;
            }
        }

        if (_unshuffledSnapshot is not null)
        {
            for (var i = 0; i < _unshuffledSnapshot.Count; i++)
            {
                if (string.Equals(_unshuffledSnapshot[i].VideoId, videoId, StringComparison.Ordinal))
                {
                    _unshuffledSnapshot[i] = _unshuffledSnapshot[i] with { IsLiked = isLiked };
                }
            }
        }

        return changed;
    }

    private void ApplyShuffleKeepingCurrentAnchored(Random? random = null)
    {
        _unshuffledSnapshot = [.. _items];
        var rng = random ?? Random.Shared;

        Track? current = CurrentTrack;
        var rest = new List<Track>(_items.Count);
        for (var i = 0; i < _items.Count; i++)
        {
            if (i != _currentIndex)
            {
                rest.Add(_items[i]);
            }
        }

        // Fisher-Yates shuffle
        for (var i = rest.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (rest[i], rest[j]) = (rest[j], rest[i]);
        }

        _items.Clear();
        if (current is not null)
        {
            _items.Add(current);
            _currentIndex = 0;
        }

        _items.AddRange(rest);
    }
}
