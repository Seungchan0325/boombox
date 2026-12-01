using System.Text.Json;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsers;
using Boombox.InnerTube.Parsing;

namespace Boombox.InnerTube;

/// <summary>
/// InnerTube authenticated write operations: likes, artist subscriptions, and playlist CRUD.
/// Automatically strips the "VL" prefix for /browse/edit_playlist and /playlist/delete.
/// </summary>
public sealed class InnerTubeWriteClient : IInnerTubeWriteClient
{
    private readonly InnerTubeClient _client;

    public InnerTubeWriteClient(InnerTubeClient client)
    {
        _client = client;
    }

    public async Task<bool> SetTrackLikeStatusAsync(
        string videoId,
        LikeStatus status,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return false;
        }

        var endpoint = status switch
        {
            LikeStatus.Like => "like/like",
            LikeStatus.Dislike => "like/dislike",
            _ => "like/removelike"
        };

        var context = _client.BuildContext();
        var req = new LikeRequest(context, new LikeTarget(VideoId: videoId));
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.LikeRequest);
        await _client.PostSerializedAsync(endpoint, json, context, cancellationToken).ConfigureAwait(false);

        _client.Cache.InvalidatePrefix("collection:VLLM");
        return true;
    }

    public async Task<bool> ApplyPlaylistEditEndpointAsync(string editEndpointJson, CancellationToken cancellationToken = default)
    {
        using var endpoint = JsonDocument.Parse(editEndpointJson);
        var playlistId = endpoint.RootElement.GetStringOrNull("playlistId");

        // The endpoint object (playlistId, actions, params) is the request body; the client adds the context.
        var raw = await _client.PostRawAsync("browse/edit_playlist", editEndpointJson, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(playlistId))
        {
            _client.Cache.InvalidatePrefix($"collection:VL{StripVlPrefix(playlistId)}");
        }

        _client.Cache.InvalidatePrefix("library:");
        using var doc = JsonDocument.Parse(raw);
        return string.Equals(doc.RootElement.GetStringOrNull("status"), "STATUS_SUCCEEDED", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> SetCollectionSavedAsync(CollectionLibraryToggle toggle, bool save, CancellationToken cancellationToken = default)
    {
        bool done;
        if (!string.IsNullOrWhiteSpace(toggle.PlaylistId))
        {
            var context = _client.BuildContext();
            var req = new LikeRequest(context, new LikeTarget(PlaylistId: toggle.PlaylistId));
            var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.LikeRequest);
            await _client.PostSerializedAsync(save ? "like/like" : "like/removelike", json, context, cancellationToken).ConfigureAwait(false);
            done = true;
        }
        else
        {
            var token = save ? toggle.SaveFeedbackToken : toggle.RemoveFeedbackToken;
            done = !string.IsNullOrWhiteSpace(token) && await SendFeedbackAsync(new[] { token }, cancellationToken).ConfigureAwait(false);
        }

        _client.Cache.InvalidatePrefix("library:");
        _client.Cache.InvalidatePrefix("collection:");
        return done;
    }

    public async Task<bool> SendFeedbackAsync(IReadOnlyList<string> feedbackTokens, CancellationToken cancellationToken = default)
    {
        var tokens = feedbackTokens.Where(static t => !string.IsNullOrWhiteSpace(t)).ToArray();
        if (tokens.Length == 0)
        {
            return false;
        }

        var context = _client.BuildContext();
        var req = new FeedbackRequest(context, tokens);
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.FeedbackRequest);
        var raw = await _client.PostSerializedAsync("feedback", json, context, cancellationToken).ConfigureAwait(false);

        // Feedback also saves/removes library items and removes history entries.
        _client.Cache.InvalidatePrefix("library:");
        _client.Cache.InvalidatePrefix("browse:FEmusic_history");
        return FeedbackParser.AllProcessed(raw);
    }

    public async Task<bool> SetArtistSubscriptionAsync(
        string channelId,
        bool subscribe,
        string? paramsToken = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return false;
        }

        // Artist pages can be addressed by "MPLA" + channel id; the subscribe API wants the bare
        // channel id ("UC...").
        if (channelId.StartsWith("MPLA", StringComparison.Ordinal) && channelId.Length > 4)
        {
            channelId = channelId[4..];
        }

        var endpoint = subscribe ? "subscription/subscribe" : "subscription/unsubscribe";
        var context = _client.BuildContext();
        var req = new SubscribeRequest(context, [channelId], paramsToken);
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.SubscribeRequest);
        await _client.PostSerializedAsync(endpoint, json, context, cancellationToken).ConfigureAwait(false);

        // Artist pages are cached by browse id, which is often not the channel that was subscribed to.
        _client.Cache.InvalidatePrefix("artist:");
        _client.Cache.InvalidatePrefix("library:");
        return true;
    }

    public async Task<string?> CreatePlaylistAsync(
        string title,
        string? description = null,
        string privacyStatus = "PRIVATE",
        IReadOnlyList<string>? videoIds = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Playlist title cannot be empty.", nameof(title));
        }

        var context = _client.BuildContext();
        var ids = videoIds is { Count: > 0 } ? videoIds.ToArray() : null;
        var req = new CreatePlaylistRequest(
            context,
            title.Trim(),
            string.IsNullOrWhiteSpace(description) ? string.Empty : description.Trim(),
            privacyStatus,
            ids);

        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.CreatePlaylistRequest);
        var raw = await _client.PostSerializedAsync("playlist/create", json, context, cancellationToken).ConfigureAwait(false);

        _client.Cache.InvalidatePrefix("library:");

        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.GetStringOrNull("playlistId");
    }

    public async Task<bool> AddTracksToPlaylistAsync(string playlistId, IReadOnlyList<string> videoIds, CancellationToken cancellationToken = default)
    {
        if (videoIds.Count == 0)
        {
            return true;
        }

        var pureId = StripVlPrefix(playlistId);
        var context = _client.BuildContext();
        var actions = videoIds
            .Distinct(StringComparer.Ordinal)
            .Select(static id => new EditPlaylistAction(Action: "ACTION_ADD_VIDEO", AddedVideoId: id, DedupeOption: "DEDUPE_OPTION_SKIP"))
            .ToArray();
        var json = JsonSerializer.Serialize(new EditPlaylistRequest(context, pureId, actions), InnerTubeJsonContext.Default.EditPlaylistRequest);
        var raw = await _client.PostSerializedAsync("browse/edit_playlist", json, context, cancellationToken).ConfigureAwait(false);

        _client.Cache.InvalidatePrefix($"collection:VL{pureId}");
        _client.Cache.InvalidatePrefix("library:");

        using var doc = JsonDocument.Parse(raw);
        return string.Equals(doc.RootElement.GetStringOrNull("status"), "STATUS_SUCCEEDED", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<PlaylistEditResult> AddTrackToPlaylistAsync(
        string playlistId,
        string videoId,
        bool allowDuplicate = false,
        CancellationToken cancellationToken = default)
    {
        var pureId = StripVlPrefix(playlistId);
        var context = _client.BuildContext();
        var action = new EditPlaylistAction(
            Action: "ACTION_ADD_VIDEO",
            AddedVideoId: videoId,
            DedupeOption: allowDuplicate ? "DEDUPE_OPTION_SKIP" : "DEDUPE_OPTION_CHECK");

        var req = new EditPlaylistRequest(context, pureId, [action]);
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.EditPlaylistRequest);
        var raw = await _client.PostSerializedAsync("browse/edit_playlist", json, context, cancellationToken).ConfigureAwait(false);

        _client.Cache.InvalidatePrefix($"collection:VL{pureId}");
        _client.Cache.InvalidatePrefix("library:");

        using var doc = JsonDocument.Parse(raw);
        var status = doc.RootElement.GetStringOrNull("status");
        string? addedSetVideoId = null;

        if (doc.RootElement.TryGetProperty("playlistEditResults", out var results) &&
            results.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in results.EnumerateArray())
            {
                if (item.TryNavigate(out var svid, "playlistEditVideoAddedResultData", "setVideoId") &&
                    svid.ValueKind == JsonValueKind.String)
                {
                    addedSetVideoId = svid.AsStringOrNull();
                    break;
                }
            }
        }

        var succeeded = string.Equals(status, "STATUS_SUCCEEDED", StringComparison.OrdinalIgnoreCase);
        return new PlaylistEditResult(succeeded, addedSetVideoId, status);
    }

    public async Task<bool> RemoveTrackFromPlaylistAsync(
        string playlistId,
        string videoId,
        string setVideoId,
        CancellationToken cancellationToken = default)
    {
        var pureId = StripVlPrefix(playlistId);
        var context = _client.BuildContext();
        var action = new EditPlaylistAction(
            Action: "ACTION_REMOVE_VIDEO",
            RemovedVideoId: videoId,
            SetVideoId: setVideoId);

        var req = new EditPlaylistRequest(context, pureId, [action]);
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.EditPlaylistRequest);
        var raw = await _client.PostSerializedAsync("browse/edit_playlist", json, context, cancellationToken).ConfigureAwait(false);

        _client.Cache.InvalidatePrefix($"collection:VL{pureId}");
        _client.Cache.InvalidatePrefix("library:");

        return ParseEditStatusSucceeded(raw);
    }

    public async Task<bool> MoveTrackInPlaylistAsync(
        string playlistId,
        string setVideoId,
        string? successorSetVideoId,
        CancellationToken cancellationToken = default)
    {
        var pureId = StripVlPrefix(playlistId);
        var context = _client.BuildContext();
        var action = new EditPlaylistAction(
            Action: "ACTION_MOVE_VIDEO_BEFORE",
            SetVideoId: setVideoId,
            MovedSetVideoIdSuccessor: string.IsNullOrWhiteSpace(successorSetVideoId) ? null : successorSetVideoId);

        var req = new EditPlaylistRequest(context, pureId, [action]);
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.EditPlaylistRequest);
        var raw = await _client.PostSerializedAsync("browse/edit_playlist", json, context, cancellationToken).ConfigureAwait(false);

        _client.Cache.InvalidatePrefix($"collection:VL{pureId}");
        return ParseEditStatusSucceeded(raw);
    }

    public async Task<bool> UpdatePlaylistMetadataAsync(
        string playlistId,
        string? newTitle = null,
        string? newDescription = null,
        string? privacyStatus = null,
        CancellationToken cancellationToken = default)
    {
        var pureId = StripVlPrefix(playlistId);
        var actions = new List<EditPlaylistAction>();

        if (!string.IsNullOrWhiteSpace(newTitle))
        {
            actions.Add(new EditPlaylistAction("ACTION_SET_PLAYLIST_NAME", PlaylistName: newTitle.Trim()));
        }

        if (newDescription is not null)
        {
            actions.Add(new EditPlaylistAction("ACTION_SET_PLAYLIST_DESCRIPTION", PlaylistDescription: newDescription.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(privacyStatus))
        {
            actions.Add(new EditPlaylistAction("ACTION_SET_PLAYLIST_PRIVACY", PlaylistPrivacy: privacyStatus));
        }

        if (actions.Count == 0)
        {
            return true;
        }

        var context = _client.BuildContext();
        var req = new EditPlaylistRequest(context, pureId, [.. actions]);
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.EditPlaylistRequest);
        var raw = await _client.PostSerializedAsync("browse/edit_playlist", json, context, cancellationToken).ConfigureAwait(false);

        _client.Cache.InvalidatePrefix($"collection:VL{pureId}");
        _client.Cache.InvalidatePrefix("library:");
        return ParseEditStatusSucceeded(raw);
    }

    public async Task<bool> DeletePlaylistAsync(
        string playlistId,
        CancellationToken cancellationToken = default)
    {
        var pureId = StripVlPrefix(playlistId);
        var context = _client.BuildContext();
        var req = new DeletePlaylistRequest(context, pureId);
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.DeletePlaylistRequest);
        await _client.PostSerializedAsync("playlist/delete", json, context, cancellationToken).ConfigureAwait(false);

        _client.Cache.InvalidatePrefix($"collection:VL{pureId}");
        _client.Cache.InvalidatePrefix("library:");
        return true;
    }

    public static string StripVlPrefix(string playlistId)
    {
        var trimmed = playlistId.Trim();
        return trimmed.StartsWith("VL", StringComparison.Ordinal) && trimmed.Length > 2
            ? trimmed[2..]
            : trimmed;
    }

    private static bool ParseEditStatusSucceeded(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return false;
        }

        using var doc = JsonDocument.Parse(rawJson);
        var status = doc.RootElement.GetStringOrNull("status");
        return string.Equals(status, "STATUS_SUCCEEDED", StringComparison.OrdinalIgnoreCase);
    }
}
