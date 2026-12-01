using System.Collections.Concurrent;
using Boombox.Auth;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.Messaging;

namespace Boombox.ViewModels;

/// <summary>Broadcast whenever a track's like state changes (optimistically, or on rollback).</summary>
public sealed record TrackLikeChangedMessage(string VideoId, bool IsLiked);

/// <summary>Broadcast whenever <see cref="TrackLikeService.IsDisliked"/> may have changed for a track.</summary>
public sealed record TrackDislikeChangedMessage(string VideoId);

/// <summary>
/// The single place that changes a track's like state: updates the queue, tells every open
/// view (player bar and all track rows, via <see cref="TrackLikeChangedMessage"/>) and writes
/// to the server, rolling everything back if the write fails.
/// </summary>
public sealed class TrackLikeService
{
    private readonly IQueueService _queueService;
    private readonly IInnerTubeWriteClient _writeClient;

    // Dislikes changed in this session. Tracks that are already loaded (rows, cards, cached
    // pages, the queue) still carry the state they were loaded with.
    private readonly ConcurrentDictionary<string, bool> _dislikes = new(StringComparer.Ordinal);

    public TrackLikeService(IQueueService queueService, IInnerTubeWriteClient writeClient, AuthSessionManager authSession)
    {
        _queueService = queueService;
        _writeClient = writeClient;

        // They belong to the account that made them.
        authSession.SessionInvalidated += (_, _) => _dislikes.Clear();
    }

    /// <summary>The current dislike state, including changes made since the track was loaded.</summary>
    public bool IsDisliked(Track track)
        => _dislikes.TryGetValue(track.VideoId, out var disliked) ? disliked : track.IsDisliked;

    /// <summary>Sets the like state; throws if the server write fails (after rolling back).</summary>
    public async Task SetLikedAsync(string videoId, bool isLiked)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return;
        }

        // Liking a track, or clearing its like, also clears a dislike.
        var previousDislike = ChangedDislike(videoId);
        Publish(videoId, isLiked);
        PublishDislike(videoId, false);
        try
        {
            await _writeClient.SetTrackLikeStatusAsync(videoId, isLiked ? LikeStatus.Like : LikeStatus.Indifferent);
        }
        catch
        {
            Publish(videoId, !isLiked);
            PublishDislike(videoId, previousDislike);
            throw;
        }
    }

    /// <summary>Dislikes (or clears the dislike of) a track; a dislike also drops any like.</summary>
    public async Task SetDislikedAsync(string videoId, bool disliked, bool wasLiked)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return;
        }

        var previousDislike = ChangedDislike(videoId);
        PublishDislike(videoId, disliked);
        if (disliked && wasLiked)
        {
            Publish(videoId, false);
        }

        try
        {
            await _writeClient.SetTrackLikeStatusAsync(videoId, disliked ? LikeStatus.Dislike : LikeStatus.Indifferent);
        }
        catch
        {
            PublishDislike(videoId, previousDislike);
            if (disliked && wasLiked)
            {
                Publish(videoId, true);
            }

            throw;
        }
    }

    private bool? ChangedDislike(string videoId)
        => _dislikes.TryGetValue(videoId, out var disliked) ? disliked : null;

    /// <param name="disliked">Null goes back to the state the track was loaded with.</param>
    private void PublishDislike(string videoId, bool? disliked)
    {
        if (disliked is { } value)
        {
            _dislikes[videoId] = value;
        }
        else
        {
            _dislikes.TryRemove(videoId, out _);
        }

        WeakReferenceMessenger.Default.Send(new TrackDislikeChangedMessage(videoId));
    }

    private void Publish(string videoId, bool isLiked)
    {
        _queueService.UpdateTrackLikeState(videoId, isLiked);
        WeakReferenceMessenger.Default.Send(new TrackLikeChangedMessage(videoId, isLiked));
    }
}
