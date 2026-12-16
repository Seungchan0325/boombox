using System.Text.Json.Serialization;

namespace Boombox.Core.Models;

public sealed record ArtistRef(
    string Name,
    string? BrowseId = null);

public sealed record AlbumRef(
    string Title,
    string? BrowseId = null);

public sealed record Track(
    string VideoId,
    string Title,
    IReadOnlyList<ArtistRef> Artists,
    AlbumRef? Album = null,
    TimeSpan Duration = default,
    string? ThumbnailUrl = null,
    double? LoudnessDb = null,
    bool IsLiked = false,
    string? SetVideoId = null)
{
    /// <summary>The row carries YouTube Music's explicit ("E") badge.</summary>
    public bool IsExplicit { get; init; }

    /// <summary>The track's like button is on dislike.</summary>
    public bool IsDisliked { get; init; }

    /// <summary>
    /// YouTube Music's <c>musicVideoType</c> (MUSIC_VIDEO_TYPE_ATV / OMV / UGC / PODCAST_EPISODE …)
    /// from the row's watch endpoint; null when the server didn't say. Persisted with the queue and
    /// offline tracks so lyrics can tell a song from a music video. See <see cref="MusicVideoTypes"/>.
    /// </summary>
    public string? MusicVideoType { get; init; }

    /// <summary>False for rows YouTube Music greys out (removed / blocked); they can't be played.</summary>
    [JsonIgnore]
    public bool IsAvailable { get; init; } = true;

    /// <summary>Chart position ("1") and its trend ("up" / "down" / "same") from customIndexColumn.</summary>
    [JsonIgnore]
    public string? RankText { get; init; }

    [JsonIgnore]
    public string? RankTrend { get; init; }

    /// <summary>The track number the server shows (album tracks), instead of a 1..N count.</summary>
    [JsonIgnore]
    public string? IndexText { get; init; }

    /// <summary>"1.2억회 재생" style play count, when the row carries one.</summary>
    [JsonIgnore]
    public string? PlayCountText { get; init; }

    /// <summary>Song-level library state (separate from likes) and its feedback tokens.</summary>
    [JsonIgnore]
    public bool? IsInLibrary { get; init; }

    [JsonIgnore]
    public string? LibraryAddToken { get; init; }

    [JsonIgnore]
    public string? LibraryRemoveToken { get; init; }

    /// <summary>Server menu actions backed by a feedback token (기록에서 삭제, 관심 없음, 다시 듣기에 고정...).</summary>
    [JsonIgnore]
    public IReadOnlyList<MenuFeedbackAction> FeedbackActions { get; init; } = [];

    // Derived display text; not persisted with the queue.
    [JsonIgnore]
    public string ArtistsDisplay => Artists.Count > 0
        ? string.Join(", ", Artists.Select(static a => a.Name))
        : string.Empty;
}

/// <summary>Values of InnerTube's <c>musicVideoType</c> and what they mean for lyrics.</summary>
public static class MusicVideoTypes
{
    /// <summary>The song's audio track ("Art Track"): album timing.</summary>
    public const string Atv = "MUSIC_VIDEO_TYPE_ATV";

    /// <summary>Official music video: often an intro or outro around the song.</summary>
    public const string Omv = "MUSIC_VIDEO_TYPE_OMV";

    /// <summary>User-generated video (live clips, covers, fan uploads).</summary>
    public const string Ugc = "MUSIC_VIDEO_TYPE_UGC";

    /// <summary>A song the user uploaded to their library: an audio file like an ATV.</summary>
    public const string PrivatelyOwnedTrack = "MUSIC_VIDEO_TYPE_PRIVATELY_OWNED_TRACK";

    public const string PodcastEpisode = "MUSIC_VIDEO_TYPE_PODCAST_EPISODE";

    /// <summary>
    /// True when the type says the item is not the song's own audio (music video, user video,
    /// podcast…), so album-timed lyrics can't be trusted to line up. False for songs and for an
    /// unknown (null) type.
    /// </summary>
    public static bool IsNotSongAudio(string? musicVideoType)
        => !string.IsNullOrWhiteSpace(musicVideoType) &&
           !string.Equals(musicVideoType, Atv, StringComparison.Ordinal) &&
           !string.Equals(musicVideoType, PrivatelyOwnedTrack, StringComparison.Ordinal);

    /// <summary>
    /// True for a music video, user video or podcast episode: items with a 16:9 picture rather than
    /// square album art. False for songs and for an unknown (null) type.
    /// </summary>
    public static bool IsWideMedia(string? musicVideoType)
        => string.Equals(musicVideoType, Omv, StringComparison.Ordinal) ||
           string.Equals(musicVideoType, Ugc, StringComparison.Ordinal) ||
           string.Equals(musicVideoType, PodcastEpisode, StringComparison.Ordinal);

    /// <summary>The type of <paramref name="videoId"/>'s row in a list (e.g. a /next queue), or null.</summary>
    public static string? FindIn(IEnumerable<Track> tracks, string videoId)
        => tracks.FirstOrDefault(t => string.Equals(t.VideoId, videoId, StringComparison.Ordinal))?.MusicVideoType;
}

public sealed record PlaylistSummary(
    string PlaylistId,
    string Title,
    string? Subtitle = null,
    string? ThumbnailUrl = null,
    int? TrackCount = null,
    bool IsOwned = false);

public enum AudioQuality
{
    High = 0,   // Premium 256 kbps (itag 141 / 774)
    Normal = 1, // ~128 kbps (itag 140 / 251)
    Low = 2     // ~50-70 kbps (itag 139 / 250 / 249)
}

public enum CodecPreference
{
    AacFirst = 0,
    OpusFirst = 1
}

public readonly record struct ByteRange(long Start, long End)
{
    [JsonIgnore]
    public long Length => End >= Start ? (End - Start + 1) : 0;
}

public abstract record StreamSource;

public sealed record DirectHttpStreamSource(
    Uri Url,
    IReadOnlyDictionary<string, string>? Headers = null) : StreamSource;

/// <param name="IsOffline">Saved by the user (Tier 1) rather than by the smart cache (Tier 2).</param>
public sealed record LocalFileStreamSource(
    string FilePath,
    bool IsOffline = false) : StreamSource;

public sealed record SabrUmpStreamSource(
    Uri ServerAbrStreamingUrl,
    string? VideoPlaybackUmpConfig = null) : StreamSource;

public sealed record PlaybackTrackingUrls(
    string? PlaybackUrl,
    string? WatchtimeUrl);

/// <summary>The settings a stream was resolved for; the resolver's format choice depends on all three.</summary>
public sealed record StreamProfile(AudioQuality Quality, CodecPreference Codec, bool IsOpusSupported)
{
    /// <summary>Stored in the stream_cache table: keep it stable.</summary>
    [JsonIgnore]
    public string Key => $"{(int)Quality}:{(int)Codec}:{(IsOpusSupported ? 1 : 0)}";
}

public sealed record ResolvedAudioStream(
    string VideoId,
    int Itag,
    string MimeType,
    long ContentLength,
    StreamSource Source,
    DateTimeOffset ExpiresAtUtc,
    ByteRange? InitRange = null,
    ByteRange? IndexRange = null,
    double? LoudnessDb = null,
    int? BitrateBps = null,
    PlaybackTrackingUrls? TrackingUrls = null,
    StreamProfile? Profile = null)
{
    public static readonly TimeSpan ProactiveRefreshMargin = TimeSpan.FromMinutes(15);

    public bool IsNearExpiry(DateTimeOffset utcNow)
        => ExpiresAtUtc - utcNow <= ProactiveRefreshMargin;
}

public enum LikeStatus
{
    Indifferent = 0,
    Like = 1,
    Dislike = 2
}

public enum BrowseItemKind
{
    Track = 0,
    Album = 1,
    Playlist = 2,
    Artist = 3,
    Category = 4,

    // Dynamic radio/mix (RDAMVM…, RDEM…, RDTMAK…): has no /browse page; it is played through /next.
    Mix = 5
}

public sealed record MoodChip(
    string Label,
    string? Params,
    bool IsSelected = false);

/// <summary>
/// One run of display text (e.g. a card subtitle "앨범 • C JAMM"). Runs that point at an
/// artist, album or playlist carry the target so the UI can render them as links.
/// </summary>
public sealed record TextLink(
    string Text,
    BrowseItemKind? TargetKind = null,
    string? TargetBrowseId = null)
{
    [JsonIgnore]
    public bool IsLink => TargetKind is not null && !string.IsNullOrWhiteSpace(TargetBrowseId);
}

public sealed record BrowseItem(
    BrowseItemKind Kind,
    string Title,
    string? Subtitle = null,
    string? ThumbnailUrl = null,
    string? BrowseId = null,
    string? BrowseParams = null,
    string? PlaylistId = null,
    Track? Track = null,
    bool IsVideo = false,
    IReadOnlyList<TextLink>? SubtitleRuns = null,
    // watchEndpoint/watchPlaylistEndpoint params (mixes need them to start the right radio).
    string? WatchParams = null)
{
    /// <summary>A playlist card whose menu offers edit/delete, i.e. one of your playlists.</summary>
    public bool IsOwned { get; init; }

    /// <summary>Mood / genre buttons: the colour (ARGB) of the stripe on their left edge.</summary>
    public uint? StripeColor { get; init; }

    /// <summary>Server menu actions backed by a feedback token (관심 없음, 다시 듣기에 고정...).</summary>
    public IReadOnlyList<MenuFeedbackAction> FeedbackActions { get; init; } = [];
}

/// <summary>A menu entry the server backs with a feedback token, shown with the server's own label.</summary>
public sealed record MenuFeedbackAction(string Text, string FeedbackToken, string? IconType = null);

public enum SearchSuggestionKind
{
    Text = 0,
    History = 1,
    Entity = 2
}

/// <param name="Query">What to search for when chosen (text/history).</param>
/// <param name="FeedbackToken">History only: token that removes the entry (POST feedback).</param>
/// <param name="Item">Entity only: the song/artist/album to open or play directly.</param>
public sealed record SearchSuggestion(
    SearchSuggestionKind Kind,
    string Text,
    string? Query = null,
    string? FeedbackToken = null,
    BrowseItem? Item = null);

public enum BrowseSectionLayout
{
    Carousel = 0,
    TrackList = 1,
    CategoryGrid = 2,

    /// <summary>A grid of cards that is the whole page. Pages that only have shelves show it as a carousel.</summary>
    CardGrid = 3
}

public sealed record BrowseSection(
    string Title,
    IReadOnlyList<BrowseItem> Items,
    string? MoreBrowseId = null,
    string? MoreParams = null,
    BrowseSectionLayout Layout = BrowseSectionLayout.Carousel,
    string? Strapline = null)
{
    /// <summary>The search "top result" card (musicCardShelfRenderer): first item is the entity.</summary>
    public bool IsTopResult { get; init; }

    /// <summary>Untitled search results of any kind (songs, albums, artists...), not a shelf of one kind.</summary>
    public bool IsLooseRows { get; init; }

    /// <summary>
    /// Rows in each column of a horizontally scrolling shelf (numItemsPerColumn). Null for sections
    /// that aren't shelves, such as the grids on the moods &amp; genres page.
    /// </summary>
    public int? ItemsPerColumn { get; init; }

    /// <summary>Search filter params behind a result shelf's "모두 보기" (bottomEndpoint.searchEndpoint).</summary>
    public string? MoreSearchParams { get; init; }

    /// <summary>Continuation that reloads this shelf (a playlist's 추천 "새로고침").</summary>
    public string? ReloadContinuation { get; init; }

    /// <summary>Top result card buttons (셔플, 믹스...) that start playback through /next.</summary>
    public IReadOnlyList<CardAction> CardActions { get; init; } = [];
}

/// <summary>A play button on a search top-result card (watchPlaylistEndpoint / watchEndpoint).</summary>
public sealed record CardAction(string Label, string? PlaylistId, string? VideoId, string? Params, string? IconType)
{
    public string Glyph => IconType switch
    {
        "MUSIC_SHUFFLE" => "\uE8B1",
        "MIX" => "\uE93E",
        _ => "\uE768"
    };

    /// <summary>
    /// The server's card buttons worth showing next to the card's own play button. A song card
    /// lists a plain "\uC7AC\uC0DD" (watchEndpoint, no playlist) that does exactly what that button does,
    /// so screen readers heard two "\uC7AC\uC0DD" buttons; it's left out, as is one labelled like ours.
    /// </summary>
    public static IEnumerable<CardAction> BesidesPlayButton(IEnumerable<CardAction> actions, string playButtonLabel)
        => actions.Where(action =>
            !string.IsNullOrWhiteSpace(action.PlaylistId) &&
            !string.Equals(action.Label, playButtonLabel, StringComparison.CurrentCultureIgnoreCase));
}

public sealed record BrowseFeedPage(
    IReadOnlyList<BrowseSection> Sections,
    IReadOnlyList<MoodChip> MoodChips,
    string? ContinuationToken = null)
{
    /// <summary>Search spelling correction ("Showing results for" / "Did you mean").</summary>
    public SearchCorrection? Correction { get; init; }

    /// <summary>Informational message from the server (e.g. region or permission notice).</summary>
    public string? Notice { get; init; }

    /// <summary>Charts only: country codes the chart can be switched to ("ZZ" = global).</summary>
    public IReadOnlyList<string> CountryOptions { get; init; } = [];

    /// <summary>Charts only: the country currently shown, as the code when known.</summary>
    public string? SelectedCountry { get; init; }

    /// <summary>Search only: the result sources ("YT Music" | "보관함") from tabbedSearchResultsRenderer.</summary>
    public IReadOnlyList<SearchSourceTab> SearchTabs { get; init; } = [];

    /// <summary>Library pages: the "정렬 기준" options (each reloads the page with its continuation).</summary>
    public IReadOnlyList<ReloadOption> SortOptions { get; init; } = [];
}

/// <summary>
/// A server option that reloads the current list (library sort order, collection filter chip):
/// browseSectionListReloadEndpoint → reloadContinuationData.continuation.
/// </summary>
public sealed record ReloadOption(string Label, string ReloadContinuation, bool IsSelected);

/// <summary>Your playlist's sort menu: picking one replays its playlistEditEndpoint (raw JSON).</summary>
public sealed record PlaylistSortOption(string Label, string EditEndpointJson, bool IsSelected);

/// <param name="Params">Search params that select this source (null for the catalog tab).</param>
public sealed record SearchSourceTab(string Title, string? Params, bool IsSelected);

/// <param name="Query">The corrected query.</param>
/// <param name="OriginalQuery">What the user typed, when results were auto-corrected.</param>
/// <param name="AutoCorrected">True for "Showing results for"; false for a "Did you mean" suggestion.</param>
public sealed record SearchCorrection(string Query, string? OriginalQuery, bool AutoCorrected);

public sealed record CollectionDetail(
    string BrowseId,
    string? PlaylistId,
    string Title,
    string? Subtitle,
    string? Description,
    string? ThumbnailUrl,
    string? AuthorName,
    string? AuthorBrowseId,
    string? YearText,
    bool IsAlbum,
    bool IsOwned,
    bool IsLikedSongs,
    IReadOnlyList<Track> Tracks,
    string? ContinuationToken = null)
{
    /// <summary>
    /// Entries of the track list that couldn't be read. Above zero, <see cref="Tracks"/> or
    /// <see cref="ContinuationToken"/> may be missing something, so a missing track proves nothing.
    /// </summary>
    public int SkippedItemCount { get; init; }

    /// <summary>
    /// The server's song count and total length, in its own words. It can count songs that aren't
    /// in <see cref="Tracks"/>, so it's only shown when there are no tracks to count.
    /// </summary>
    public string? ServerStats { get; init; }

    /// <summary>Save-to-library toggle from the header (null when the page has none, e.g. your own playlist).</summary>
    public CollectionLibraryToggle? LibraryToggle { get; init; }

    /// <summary>Your playlist's privacy (PUBLIC / UNLISTED / PRIVATE) from the editable header.</summary>
    public string? PrivacyStatus { get; init; }

    /// <summary>The album is marked explicit (MUSIC_EXPLICIT_BADGE).</summary>
    public bool IsExplicit { get; init; }

    /// <summary>Shelves under the track list (other versions, more from the artist, …).</summary>
    public IReadOnlyList<BrowseSection> RelatedSections { get; init; } = [];

    /// <summary>Mood / genre chips above the tracks (liked songs), each reloading the track list.</summary>
    public IReadOnlyList<ReloadOption> FilterChips { get; init; } = [];

    /// <summary>Your playlist: continuation of the section list that holds the 추천 (suggestions) shelf.</summary>
    public string? SuggestionsContinuation { get; init; }

    /// <summary>Your playlist's server-side sort menu (수동 정렬, 최근 날짜, 제목...).</summary>
    public IReadOnlyList<PlaylistSortOption> SortOptions { get; init; } = [];
}

/// <param name="IsSaved">Currently in the library.</param>
/// <param name="PlaylistId">likeEndpoint target (like/like ↔ like/removelike), when the toggle uses it.</param>
/// <param name="SaveFeedbackToken">feedbackEndpoint token that saves, when the toggle uses feedback.</param>
/// <param name="RemoveFeedbackToken">feedbackEndpoint token that removes.</param>
public sealed record CollectionLibraryToggle(
    bool IsSaved,
    string? PlaylistId,
    string? SaveFeedbackToken,
    string? RemoveFeedbackToken);

public sealed record ArtistDetail(
    string BrowseId,
    string Name,
    string? Description,
    string? BannerThumbnailUrl,
    string? SubscriberCountText,
    bool IsSubscribed,
    string? SubscribeParams,
    string? ShufflePlaylistId,
    string? RadioPlaylistId,
    IReadOnlyList<Track> TopSongs,
    string? TopSongsBrowseId,
    IReadOnlyList<BrowseSection> Sections,
    // The channel to (un)subscribe; on YouTube Music it often differs from the artist browseId.
    string? SubscribeChannelId = null,
    string? MonthlyListenerCountText = null,
    string? ShuffleParams = null,
    string? RadioParams = null);

public sealed record WatchNextQueueResult(
    IReadOnlyList<Track> Tracks,
    string? PlaylistId = null,
    string? AutomixPlaylistId = null,
    string? AutomixParams = null,
    string? LyricsBrowseId = null,
    string? RelatedBrowseId = null,
    string? ContinuationToken = null)
{
    /// <summary>Radio tuner chips above the queue (전체 / 친숙한 곡 / 숨은 명곡 / moods).</summary>
    public IReadOnlyList<QueueChip> Chips { get; init; } = [];

    /// <summary>The queue's source (album, playlist or mix name) from the playlist panel.</summary>
    public string? SourceTitle { get; init; }
}

/// <summary>A queue tuner chip: re-requests /next with its playlist id and params.</summary>
public sealed record QueueChip(string Title, string? PlaylistId, string? Params, bool IsSelected);

public sealed record PlaylistEditResult(
    bool Succeeded,
    string? AddedSetVideoId = null,
    string? Status = null);

public sealed record PersistedPlaybackState(
    Track? CurrentTrack,
    long PositionMs,
    double Volume,
    bool IsMuted,
    bool IsShuffleEnabled,
    RepeatMode RepeatMode,
    int CurrentIndex,
    IReadOnlyList<Track> Queue);

/// <summary>A playlist or album the user opened recently; feeds the taskbar JumpList.</summary>
public sealed record RecentCollectionEntry(string BrowseId, string Title);
