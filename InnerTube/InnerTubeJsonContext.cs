using System.Text.Json.Serialization;

namespace Boombox.InnerTube;

public sealed record InnerTubeContext(
    [property: JsonPropertyName("client")] InnerTubeClientContext Client,
    [property: JsonPropertyName("user")] InnerTubeUserContext User,
    [property: JsonPropertyName("request")] InnerTubeRequestContext Request);

public sealed record InnerTubeClientContext(
    [property: JsonPropertyName("clientName")] string ClientName,
    [property: JsonPropertyName("clientVersion")] string ClientVersion,
    [property: JsonPropertyName("hl")] string Hl,
    [property: JsonPropertyName("gl")] string Gl,
    [property: JsonPropertyName("utcOffsetMinutes")] int UtcOffsetMinutes,
    [property: JsonPropertyName("osName")] string OsName = "Windows",
    [property: JsonPropertyName("osVersion")] string OsVersion = "10.0",
    [property: JsonPropertyName("platform")] string Platform = "DESKTOP",
    [property: JsonPropertyName("originalUrl")] string OriginalUrl = "https://music.youtube.com/",
    [property: JsonPropertyName("visitorData")] string? VisitorData = null);

public sealed record InnerTubeUserContext(
    [property: JsonPropertyName("lockedSafetyMode")] bool LockedSafetyMode = false);

public sealed record InnerTubeRequestContext(
    [property: JsonPropertyName("useSsl")] bool UseSsl = true);

public sealed record SearchRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("params")] string? Params = null);

public sealed record SearchSuggestionsRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("input")] string Input);

public sealed record BrowseFormData(
    [property: JsonPropertyName("selectedValues")] string[] SelectedValues);

public sealed record BrowseRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("browseId")] string? BrowseId = null,
    [property: JsonPropertyName("params")] string? Params = null,
    [property: JsonPropertyName("continuation")] string? Continuation = null,
    [property: JsonPropertyName("formData")] BrowseFormData? FormData = null);

public sealed record NextRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("videoId")] string? VideoId = null,
    [property: JsonPropertyName("playlistId")] string? PlaylistId = null,
    [property: JsonPropertyName("params")] string? Params = null,
    [property: JsonPropertyName("continuation")] string? Continuation = null,
    [property: JsonPropertyName("enablePersistentPlaylistPanel")] bool EnablePersistentPlaylistPanel = true,
    [property: JsonPropertyName("isAudioOnly")] bool IsAudioOnly = true,
    [property: JsonPropertyName("tunerSettingValue")] string TunerSettingValue = "AUTOMIX_SETTING_NORMAL");

public sealed record GetQueueRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("videoIds")] string[]? VideoIds = null,
    [property: JsonPropertyName("playlistId")] string? PlaylistId = null);

public sealed record LikeTarget(
    [property: JsonPropertyName("videoId")] string? VideoId = null,
    [property: JsonPropertyName("playlistId")] string? PlaylistId = null);

public sealed record LikeRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("target")] LikeTarget Target);

public sealed record FeedbackRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("feedbackTokens")] string[] FeedbackTokens);

public sealed record SubscribeRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("channelIds")] string[] ChannelIds,
    [property: JsonPropertyName("params")] string? Params = null);

public sealed record CreatePlaylistRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("privacyStatus")] string PrivacyStatus = "PRIVATE",
    [property: JsonPropertyName("videoIds")] string[]? VideoIds = null);

public sealed record EditPlaylistAction(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("playlistName")] string? PlaylistName = null,
    [property: JsonPropertyName("playlistDescription")] string? PlaylistDescription = null,
    [property: JsonPropertyName("playlistPrivacy")] string? PlaylistPrivacy = null,
    [property: JsonPropertyName("addedVideoId")] string? AddedVideoId = null,
    [property: JsonPropertyName("dedupeOption")] string? DedupeOption = null,
    [property: JsonPropertyName("removedVideoId")] string? RemovedVideoId = null,
    [property: JsonPropertyName("setVideoId")] string? SetVideoId = null,
    [property: JsonPropertyName("movedSetVideoIdSuccessor")] string? MovedSetVideoIdSuccessor = null);

public sealed record EditPlaylistRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("playlistId")] string PlaylistId,
    [property: JsonPropertyName("actions")] EditPlaylistAction[] Actions);

public sealed record DeletePlaylistRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("playlistId")] string PlaylistId);

public sealed record PlayerRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("videoId")] string VideoId,
    [property: JsonPropertyName("playbackContext")] PlaybackContext PlaybackContext,
    [property: JsonPropertyName("serviceIntegrityDimensions")] ServiceIntegrityDimensions? ServiceIntegrityDimensions = null,
    [property: JsonPropertyName("racyCheckOk")] bool RacyCheckOk = true,
    [property: JsonPropertyName("contentCheckOk")] bool ContentCheckOk = true);

public sealed record PlaybackContext(
    [property: JsonPropertyName("contentPlaybackContext")] ContentPlaybackContext ContentPlaybackContext);

public sealed record ContentPlaybackContext(
    [property: JsonPropertyName("signatureTimestamp")] int SignatureTimestamp,
    [property: JsonPropertyName("html5Preference")] string Html5Preference = "HTML5_PREF_WANTS");

public sealed record ServiceIntegrityDimensions(
    [property: JsonPropertyName("poToken")] string PoToken);

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InnerTubeContext))]
[JsonSerializable(typeof(SearchRequest))]
[JsonSerializable(typeof(SearchSuggestionsRequest))]
[JsonSerializable(typeof(BrowseRequest))]
[JsonSerializable(typeof(NextRequest))]
[JsonSerializable(typeof(GetQueueRequest))]
[JsonSerializable(typeof(LikeRequest))]
[JsonSerializable(typeof(SubscribeRequest))]
[JsonSerializable(typeof(FeedbackRequest))]
[JsonSerializable(typeof(CreatePlaylistRequest))]
[JsonSerializable(typeof(EditPlaylistRequest))]
[JsonSerializable(typeof(DeletePlaylistRequest))]
[JsonSerializable(typeof(PlayerRequest))]
internal sealed partial class InnerTubeJsonContext : JsonSerializerContext;
