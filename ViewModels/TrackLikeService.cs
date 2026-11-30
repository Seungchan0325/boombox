using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.Messaging;

namespace Boombox.ViewModels;

/// <summary>Broadcast whenever a track's like state changes (optimistically, or on rollback).</summary>
public sealed record TrackLikeChangedMessage(string VideoId, bool IsLiked);

/// <summary>
/// The single place that changes a track's like state: updates the queue, tells every open
/// view (player bar and all track rows, via <see cref="TrackLikeChangedMessage"/>) and writes
/// to the server, rolling everything back if the write fails.
/// </summary>
public sealed class TrackLikeService
{
    private readonly IQueueService _queueService;
    private readonly IInnerTubeWriteClient _writeClient;

    public TrackLikeService(IQueueService queueService, IInnerTubeWriteClient writeClient)
    {
        _queueService = queueService;
        _writeClient = writeClient;
    }

    /// <summary>Sets the like state; throws if the server write fails (after rolling back).</summary>
    public async Task SetLikedAsync(string videoId, bool isLiked)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return;
        }

        Publish(videoId, isLiked);
        try
        {
            await _writeClient.SetTrackLikeStatusAsync(videoId, isLiked ? LikeStatus.Like : LikeStatus.Indifferent);
        }
        catch
        {
            Publish(videoId, !isLiked);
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
            if (disliked && wasLiked)
            {
                Publish(videoId, true);
            }

            throw;
        }
    }

    private void Publish(string videoId, bool isLiked)
    {
        _queueService.UpdateTrackLikeState(videoId, isLiked);
        WeakReferenceMessenger.Default.Send(new TrackLikeChangedMessage(videoId, isLiked));
    }
}
