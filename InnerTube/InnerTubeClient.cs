using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Boombox.Auth;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsers;
using Boombox.InnerTube.Parsing;

namespace Boombox.InnerTube;

public sealed class InnerTubeClient : IInnerTubeClient
{
    public const string BaseOrigin = "https://music.youtube.com";
    public const string WebRemixClientName = "WEB_REMIX";
    public const string WebRemixClientId = "67";
    public const string SongsSearchParams = "EgWKAQIIAWoMEAMQBBAJEAoQBRAV";

    private const string AccountMenuPath = "/youtubei/v1/account/account_menu";

    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36 Edg/136.0.0.0";

    private readonly HttpClient _httpClient;
    private readonly AuthSessionManager _authSession;
    private readonly FeedMemoryCache _feedCache;
    private readonly SemaphoreSlim _concurrencyGate = new(6, 6);
    private readonly SemaphoreSlim _visitorGate = new(1, 1);

    // Recent /next answers by seed video, so a lyrics lookup can reuse the queue's request
    // (see TryGetRecentNextAsync). Small and short-lived: only the songs just started.
    private readonly ConcurrentDictionary<string, (Task<WatchNextQueueResult> Next, long ExpiresAt)> _recentNext = new(StringComparer.Ordinal);
    private const int MaxRecentNext = 32;
    private static readonly TimeSpan RecentNextLifetime = TimeSpan.FromMinutes(10);

    private string? _visitorData;

    public InnerTubeClient(HttpClient httpClient, AuthSessionManager authSession, FeedMemoryCache? feedCache = null)
    {
        _httpClient = httpClient;
        _authSession = authSession;
        _feedCache = feedCache ?? new FeedMemoryCache();

        // Sign-out and expired sessions both raise this. Cached feeds (library playlists, liked
        // songs, home) belong to the old account and must not be served to the next sign-in.
        _authSession.SessionInvalidated += OnSessionInvalidated;
    }

    private void OnSessionInvalidated(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref _sessionEpoch);
        _feedCache.Clear();
        _visitorData = null;
    }

    // Bumped on sign-out/invalidation. A request that started before it must not put the old
    // account's feed back into the cache when its response arrives after the clear.
    private int _sessionEpoch;

    private void SetCachedIfSameSession<T>(int sessionEpoch, string cacheKey, T value) where T : class
    {
        if (sessionEpoch == Volatile.Read(ref _sessionEpoch))
        {
            _feedCache.Set(cacheKey, value);
        }
    }

    public FeedMemoryCache Cache => _feedCache;

    public InnerTubeContext BuildContext()
    {
        var meta = _authSession.Metadata;
        var clientVersion = !string.IsNullOrWhiteSpace(meta?.ClientVersion)
            ? meta.ClientVersion
            : $"1.{DateTime.UtcNow.AddDays(-2):yyyyMMdd}.01.00";

        var hl = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ko", StringComparison.OrdinalIgnoreCase)
            ? "ko"
            : "en";

        var gl = "KR";
        try
        {
            var region = RegionInfo.CurrentRegion.TwoLetterISORegionName;
            if (!string.IsNullOrWhiteSpace(region) && region.Length == 2)
            {
                gl = region.ToUpperInvariant();
            }
        }
        catch
        {
            // Keep default region.
        }

        var utcOffsetMinutes = (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalMinutes;
        var visitor = _visitorData ?? meta?.VisitorData;

        return new InnerTubeContext(
            Client: new InnerTubeClientContext(
                ClientName: WebRemixClientName,
                ClientVersion: clientVersion,
                Hl: hl,
                Gl: gl,
                UtcOffsetMinutes: utcOffsetMinutes,
                VisitorData: visitor),
            User: new InnerTubeUserContext(),
            Request: new InnerTubeRequestContext());
    }

    public async Task<string> PostRawAsync(
        string endpoint,
        string requestBodyJson,
        string? queryParameters = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var mergedBody = EnsureContextInJsonBody(requestBodyJson, context);

        var apiKey = _authSession.Metadata?.ApiKey;
        var sb = new StringBuilder($"{BaseOrigin}/youtubei/v1/{endpoint.TrimStart('/')}?prettyPrint=false");
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            sb.Append("&key=").Append(Uri.EscapeDataString(apiKey));
        }

        if (!string.IsNullOrWhiteSpace(queryParameters))
        {
            sb.Append('&').Append(queryParameters.TrimStart('&', '?'));
        }

        var targetUri = new Uri(sb.ToString());
        return await SendWithRetryAsync(targetUri, mergedBody, context, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> PostSerializedAsync(
        string endpoint,
        string fullSerializedJson,
        InnerTubeContext context,
        CancellationToken cancellationToken = default)
    {
        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);

        var apiKey = _authSession.Metadata?.ApiKey;
        var url = string.IsNullOrWhiteSpace(apiKey)
            ? $"{BaseOrigin}/youtubei/v1/{endpoint.TrimStart('/')}?prettyPrint=false"
            : $"{BaseOrigin}/youtubei/v1/{endpoint.TrimStart('/')}?prettyPrint=false&key={Uri.EscapeDataString(apiKey)}";

        return await SendWithRetryAsync(new Uri(url), fullSerializedJson, context, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Track>> SearchSongsAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var req = new SearchRequest(context, query.Trim(), SongsSearchParams);
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.SearchRequest);
        var raw = await PostSerializedAsync("search", json, context, cancellationToken).ConfigureAwait(false);

        var songs = SearchParser.ParseSongs(raw);
        if (songs.Count > 0)
        {
            return songs;
        }

        // Fallback to unfiltered search if the protobuf filter param yields no songs.
        var fallbackReq = new SearchRequest(context, query.Trim(), Params: null);
        var fallbackJson = JsonSerializer.Serialize(fallbackReq, InnerTubeJsonContext.Default.SearchRequest);
        var fallbackRaw = await PostSerializedAsync("search", fallbackJson, context, cancellationToken).ConfigureAwait(false);
        return SearchParser.ParseSongs(fallbackRaw);
    }

    public async Task<IReadOnlyList<SearchSuggestion>> GetSearchSuggestionsAsync(
        string input,
        CancellationToken cancellationToken = default)
    {
        // An empty input is allowed: it returns the account's recent searches.
        input ??= string.Empty;

        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var req = new SearchSuggestionsRequest(context, input.Trim());
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.SearchSuggestionsRequest);
        var raw = await PostSerializedAsync("music/get_search_suggestions", json, context, cancellationToken).ConfigureAwait(false);
        return SearchParser.ParseSuggestionItems(raw);
    }

    public async Task<BrowseFeedPage> SearchAsync(
        string query,
        string? filterParams = null,
        string? continuation = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new BrowseFeedPage([], []);
        }

        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var req = new SearchRequest(context, query.Trim(), filterParams);
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.SearchRequest);

        string raw;
        if (string.IsNullOrWhiteSpace(continuation))
        {
            raw = await PostSerializedAsync("search", json, context, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // WEB_REMIX search pages are continued with ctoken/continuation in the URL.
            var token = Uri.EscapeDataString(continuation);
            raw = await PostRawAsync("search", json, $"ctoken={token}&continuation={token}&type=next", cancellationToken)
                .ConfigureAwait(false);
        }

        // A filtered search is one paged shelf; unified results are several preview shelves.
        return BrowseFeedParser.Parse(raw, shelfContinuationIsPage: !string.IsNullOrWhiteSpace(filterParams));
    }

    public Task<BrowseFeedPage> GetHomeFeedAsync(
        string? moodParams = null,
        string? continuation = null,
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
        => GetBrowseFeedAsync("FEmusic_home", moodParams, continuation, bypassCache, cancellationToken);

    public Task<BrowseFeedPage> GetExploreFeedAsync(
        string? continuation = null,
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
        => GetBrowseFeedAsync("FEmusic_explore", null, continuation, bypassCache, cancellationToken);

    public async Task<BrowseFeedPage> GetBrowseFeedAsync(
        string browseId,
        string? browseParams = null,
        string? continuation = null,
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
    {
        var cacheKey = string.IsNullOrWhiteSpace(continuation)
            ? $"browse:{browseId}:{browseParams ?? string.Empty}"
            : null;

        if (!bypassCache && cacheKey is not null && _feedCache.TryGet<BrowseFeedPage>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        var sessionEpoch = Volatile.Read(ref _sessionEpoch);
        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var req = string.IsNullOrWhiteSpace(continuation)
            ? new BrowseRequest(context, BrowseId: browseId, Params: browseParams)
            : new BrowseRequest(context, Continuation: continuation);

        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.BrowseRequest);
        var raw = await PostSerializedAsync("browse", json, context, cancellationToken).ConfigureAwait(false);
        var parsed = BrowseFeedParser.Parse(raw);

        if (cacheKey is not null && parsed.Sections.Count > 0)
        {
            SetCachedIfSameSession(sessionEpoch, cacheKey, parsed);
        }

        return parsed;
    }

    public async Task<BrowseFeedPage> GetChartsAsync(
        string? countryCode,
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return await GetBrowseFeedAsync("FEmusic_charts", bypassCache: bypassCache, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        var cacheKey = $"browse:FEmusic_charts:{countryCode}";
        if (!bypassCache && _feedCache.TryGet<BrowseFeedPage>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        var sessionEpoch = Volatile.Read(ref _sessionEpoch);
        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var req = new BrowseRequest(context, BrowseId: "FEmusic_charts", FormData: new BrowseFormData([countryCode]));
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.BrowseRequest);
        var raw = await PostSerializedAsync("browse", json, context, cancellationToken).ConfigureAwait(false);
        var parsed = BrowseFeedParser.Parse(raw);
        if (parsed.Sections.Count > 0)
        {
            SetCachedIfSameSession(sessionEpoch, cacheKey, parsed);
        }

        return parsed;
    }

    public Task<BrowseFeedPage> GetBrowseContinuationAsync(string continuation, CancellationToken cancellationToken = default)
        => GetLibraryReloadAsync(continuation, cancellationToken);

    public async Task<BrowseFeedPage> GetLibraryReloadAsync(string reloadContinuation, CancellationToken cancellationToken = default)
    {
        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var json = JsonSerializer.Serialize(new BrowseRequest(context, Continuation: reloadContinuation), InnerTubeJsonContext.Default.BrowseRequest);
        var raw = await PostSerializedAsync("browse", json, context, cancellationToken).ConfigureAwait(false);
        return BrowseFeedParser.Parse(raw, shelfContinuationIsPage: true);
    }

    public async Task<BrowseFeedPage> GetLibraryFeedAsync(
        string browseId,
        string? sortParams = null,
        string? continuation = null,
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
    {
        // "library:" keys are dropped whenever the library changes (save/remove, playlist edits).
        var cacheKey = string.IsNullOrWhiteSpace(continuation) ? $"library:{browseId}:{sortParams}" : null;
        if (!bypassCache && cacheKey is not null && _feedCache.TryGet<BrowseFeedPage>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        var sessionEpoch = Volatile.Read(ref _sessionEpoch);
        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var req = new BrowseRequest(context, BrowseId: browseId, Params: sortParams);
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.BrowseRequest);

        string raw;
        if (string.IsNullOrWhiteSpace(continuation))
        {
            raw = await PostSerializedAsync("browse", json, context, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Library grids/shelves continue with ctoken/continuation in the URL (same body).
            var token = Uri.EscapeDataString(continuation);
            raw = await PostRawAsync("browse", json, $"ctoken={token}&continuation={token}&type=next", cancellationToken)
                .ConfigureAwait(false);
        }

        var parsed = BrowseFeedParser.Parse(raw, shelfContinuationIsPage: true);
        if (cacheKey is not null && parsed.Sections.Count > 0)
        {
            SetCachedIfSameSession(sessionEpoch, cacheKey, parsed);
        }

        return parsed;
    }

    public async Task<IReadOnlyList<PlaylistSummary>> GetLibraryPlaylistsAsync(
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
    {
        const string cacheKey = "library:playlists";
        if (!bypassCache && _feedCache.TryGet<IReadOnlyList<PlaylistSummary>>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        var sessionEpoch = Volatile.Read(ref _sessionEpoch);
        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var req = new BrowseRequest(context, BrowseId: "FEmusic_liked_playlists");
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.BrowseRequest);
        var raw = await PostSerializedAsync("browse", json, context, cancellationToken).ConfigureAwait(false);
        var playlists = LibraryAndDetailParsers.ParseLibraryPlaylists(raw);
        SetCachedIfSameSession(sessionEpoch, cacheKey, playlists);
        return playlists;
    }

    public async Task<IReadOnlyList<BrowseItem>> GetLibraryAlbumsAsync(
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
    {
        const string cacheKey = "library:albums";
        if (!bypassCache && _feedCache.TryGet<IReadOnlyList<BrowseItem>>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        var sessionEpoch = Volatile.Read(ref _sessionEpoch);
        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var req = new BrowseRequest(context, BrowseId: "FEmusic_liked_albums");
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.BrowseRequest);
        var raw = await PostSerializedAsync("browse", json, context, cancellationToken).ConfigureAwait(false);
        var albums = LibraryAndDetailParsers.ParseLibraryAlbums(raw);
        SetCachedIfSameSession(sessionEpoch, cacheKey, albums);
        return albums;
    }

    public async Task<IReadOnlyList<BrowseItem>> GetLibraryArtistsAsync(
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
    {
        const string cacheKey = "library:artists";
        if (!bypassCache && _feedCache.TryGet<IReadOnlyList<BrowseItem>>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        var sessionEpoch = Volatile.Read(ref _sessionEpoch);
        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var req = new BrowseRequest(context, BrowseId: "FEmusic_library_corpus_track_artists");
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.BrowseRequest);
        var raw = await PostSerializedAsync("browse", json, context, cancellationToken).ConfigureAwait(false);
        var artists = LibraryAndDetailParsers.ParseLibraryArtists(raw);
        SetCachedIfSameSession(sessionEpoch, cacheKey, artists);
        return artists;
    }

    public async Task<CollectionDetail> GetCollectionDetailAsync(
        string browseId,
        string? continuation = null,
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
    {
        var normalizedId = browseId.StartsWith("PL", StringComparison.Ordinal) ||
                           string.Equals(browseId, "LM", StringComparison.OrdinalIgnoreCase)
            ? $"VL{browseId}"
            : browseId;

        var cacheKey = string.IsNullOrWhiteSpace(continuation) ? $"collection:{normalizedId}" : null;
        if (!bypassCache && cacheKey is not null && _feedCache.TryGet<CollectionDetail>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        var sessionEpoch = Volatile.Read(ref _sessionEpoch);
        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var req = string.IsNullOrWhiteSpace(continuation)
            ? new BrowseRequest(context, BrowseId: normalizedId)
            : new BrowseRequest(context, Continuation: continuation);

        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.BrowseRequest);
        var raw = await PostSerializedAsync("browse", json, context, cancellationToken).ConfigureAwait(false);
        var detail = LibraryAndDetailParsers.ParseCollectionDetail(raw, normalizedId);

        if (cacheKey is not null && detail.Tracks.Count > 0)
        {
            SetCachedIfSameSession(sessionEpoch, cacheKey, detail);
        }

        return detail;
    }

    public async Task<ArtistDetail> GetArtistDetailAsync(
        string browseId,
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
    {
        var cacheKey = $"artist:{browseId}";
        if (!bypassCache && _feedCache.TryGet<ArtistDetail>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        var sessionEpoch = Volatile.Read(ref _sessionEpoch);
        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var req = new BrowseRequest(context, BrowseId: browseId);
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.BrowseRequest);
        var raw = await PostSerializedAsync("browse", json, context, cancellationToken).ConfigureAwait(false);
        var detail = LibraryAndDetailParsers.ParseArtistDetail(raw, browseId);
        SetCachedIfSameSession(sessionEpoch, cacheKey, detail);
        return detail;
    }

    public async Task<IReadOnlyList<Track>> GetQueueTracksAsync(
        string? playlistId,
        IReadOnlyList<string>? videoIds = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(playlistId) && (videoIds is null || videoIds.Count == 0))
        {
            return [];
        }

        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();

        // get_queue wants the bare playlist id (no "VL" browse prefix).
        var id = playlistId is { } p && p.StartsWith("VL", StringComparison.Ordinal) ? p[2..] : playlistId;
        var req = new GetQueueRequest(context, VideoIds: videoIds?.ToArray(), PlaylistId: string.IsNullOrWhiteSpace(id) ? null : id);
        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.GetQueueRequest);
        var raw = await PostSerializedAsync("music/get_queue", json, context, cancellationToken).ConfigureAwait(false);
        return QueueParser.ParseGetQueue(raw);
    }

    public Task<WatchNextQueueResult> GetWatchNextQueueAsync(
        string? videoId,
        string? playlistId = null,
        string? paramsToken = null,
        string? continuation = null,
        CancellationToken cancellationToken = default)
    {
        var task = GetWatchNextQueueCoreAsync(videoId, playlistId, paramsToken, continuation, cancellationToken);
        if (string.IsNullOrWhiteSpace(continuation) && !string.IsNullOrWhiteSpace(videoId))
        {
            var now = Environment.TickCount64;
            if (_recentNext.Count >= MaxRecentNext)
            {
                foreach (var (key, entry) in _recentNext)
                {
                    if (entry.ExpiresAt <= now)
                    {
                        _recentNext.TryRemove(key, out _);
                    }
                }

                if (_recentNext.Count >= MaxRecentNext)
                {
                    _recentNext.Clear();
                }
            }

            _recentNext[videoId] = (task, now + (long)RecentNextLifetime.TotalMilliseconds);
        }

        return task;
    }

    /// <summary>
    /// A /next answer for <paramref name="videoId"/> requested in the last minutes (finished or
    /// still running), so the lyrics lookup can read its lyrics tab and the video's type without
    /// sending the same request again. Null when there was none or it failed; the caller then asks itself.
    /// </summary>
    public async Task<WatchNextQueueResult?> TryGetRecentNextAsync(string videoId)
    {
        if (!_recentNext.TryGetValue(videoId, out var entry) || entry.ExpiresAt <= Environment.TickCount64)
        {
            return null;
        }

        try
        {
            return await entry.Next.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Failed or cancelled by the queue: not an answer about this video.
            return null;
        }
    }

    private async Task<WatchNextQueueResult> GetWatchNextQueueCoreAsync(
        string? videoId,
        string? playlistId,
        string? paramsToken,
        string? continuation,
        CancellationToken cancellationToken)
    {
        await EnsureVisitorDataAsync(cancellationToken).ConfigureAwait(false);
        var context = BuildContext();
        var effectivePlaylistId = string.IsNullOrWhiteSpace(continuation)
            ? (playlistId ?? $"RDAMVM{videoId}")
            : null;

        // A mix can be requested by playlistId alone (no seed video).
        var req = string.IsNullOrWhiteSpace(continuation)
            ? new NextRequest(context, VideoId: string.IsNullOrWhiteSpace(videoId) ? null : videoId, PlaylistId: effectivePlaylistId, Params: paramsToken)
            : new NextRequest(context, Continuation: continuation);

        var json = JsonSerializer.Serialize(req, InnerTubeJsonContext.Default.NextRequest);
        var raw = await PostSerializedAsync("next", json, context, cancellationToken).ConfigureAwait(false);
        return QueueParser.ParseWatchNext(raw);
    }

    /// <summary>
    /// Sends the request. When the server answers it as signed out although a session was sent, the
    /// session is over: handled like an HTTP 401 (new sign-in), which InnerTube doesn't return here.
    /// </summary>
    private async Task<string> SendWithRetryAsync(
        Uri targetUri,
        string bodyJson,
        InnerTubeContext context,
        CancellationToken cancellationToken)
    {
        var hadSession = _authSession.HasSession;
        var generation = _authSession.SessionGeneration;
        var responseText = await SendCoreAsync(targetUri, bodyJson, context, cancellationToken).ConfigureAwait(false);
        if (!hadSession || !SignedOutResponse.IsSignedOut(responseText))
        {
            return responseText;
        }

        // One endpoint's answer isn't enough to sign the user out: ask the account menu as well.
        if (!targetUri.AbsolutePath.EndsWith(AccountMenuPath, StringComparison.Ordinal))
        {
            var menuUri = new Uri($"{BaseOrigin}{AccountMenuPath}?prettyPrint=false");
            var menuText = await SendCoreAsync(menuUri, EnsureContextInJsonBody("{}", context), context, cancellationToken)
                .ConfigureAwait(false);
            if (!SignedOutResponse.IsSignedOut(menuText))
            {
                return responseText;
            }
        }

        // Signed out or in again meanwhile: the answer is about the old session.
        if (generation == _authSession.SessionGeneration)
        {
            _authSession.NotifySessionInvalidated();
        }

        throw new HttpRequestException(
            $"InnerTube answered {targetUri.AbsolutePath} as signed out.",
            inner: null,
            statusCode: HttpStatusCode.Unauthorized);
    }

    private async Task<string> SendCoreAsync(
        Uri targetUri,
        string bodyJson,
        InnerTubeContext context,
        CancellationToken cancellationToken)
    {
        await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            const int maxAttempts = 3;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, targetUri)
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                    Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
                };

                ApplyWebRemixHeaders(request, context);

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var responseText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    TryCaptureVisitorDataFromResponse(responseText);
                    return responseText;
                }

                var statusCode = (int)response.StatusCode;
                var isTransient = statusCode == 429 || statusCode >= 500;
                if (!isTransient || attempt == maxAttempts)
                {
                    var errBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    throw new HttpRequestException(
                        $"InnerTube request failed ({statusCode}) for {targetUri.AbsolutePath}: {errBody[..Math.Min(errBody.Length, 300)]}",
                        inner: null,
                        statusCode: response.StatusCode);
                }

                var backoffMs = (int)(Math.Pow(2, attempt) * 400 + Random.Shared.Next(50, 250));
                await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
            }

            throw new InvalidOperationException("Unreachable retry loop termination.");
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private static void ApplyWebRemixHeaders(HttpRequestMessage request, InnerTubeContext context)
    {
        request.Headers.TryAddWithoutValidation("Origin", BaseOrigin);
        request.Headers.TryAddWithoutValidation("Referer", $"{BaseOrigin}/");
        request.Headers.TryAddWithoutValidation("X-Origin", BaseOrigin);
        request.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", WebRemixClientId);
        request.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", context.Client.ClientVersion);
        request.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);

        var acceptLang = context.Client.Hl == "ko"
            ? "ko-KR,ko;q=0.9,en-US;q=0.8,en;q=0.7"
            : "en-US,en;q=0.9";
        request.Headers.TryAddWithoutValidation("Accept-Language", acceptLang);

        if (!string.IsNullOrWhiteSpace(context.Client.VisitorData))
        {
            request.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", context.Client.VisitorData);
        }
    }

    private async Task EnsureVisitorDataAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_visitorData) || !string.IsNullOrWhiteSpace(_authSession.Metadata?.VisitorData))
        {
            _visitorData ??= _authSession.Metadata?.VisitorData;
            return;
        }

        await _visitorGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrWhiteSpace(_visitorData) || !string.IsNullOrWhiteSpace(_authSession.Metadata?.VisitorData))
            {
                _visitorData ??= _authSession.Metadata?.VisitorData;
                return;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseOrigin}/sw.js_data");
            req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
            using var res = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return;
            }

            var text = BootstrapParser.StripXssiPrefix(
                await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));

            using var doc = JsonDocument.Parse(text);
            if (BootstrapParser.TryExtract(doc.RootElement, out var extracted, out var clientVersion) &&
                !string.IsNullOrWhiteSpace(extracted))
            {
                _visitorData = extracted;
                await _authSession.UpdateBootstrapMetadataAsync(
                    m => m with
                    {
                        VisitorData = string.IsNullOrWhiteSpace(m.VisitorData) ? extracted : m.VisitorData,
                        ClientVersion = string.IsNullOrWhiteSpace(m.ClientVersion) && clientVersion is not null
                            ? clientVersion
                            : m.ClientVersion
                    },
                    persist: false,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            // Non-fatal; responses may still supply responseContext.visitorData.
        }
        finally
        {
            _visitorGate.Release();
        }
    }

    private void TryCaptureVisitorDataFromResponse(string responseText)
    {
        if (!string.IsNullOrWhiteSpace(_visitorData))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseText);
            if (doc.RootElement.TryGetProperty("responseContext", out var rc) &&
                rc.TryGetProperty("visitorData", out var vd) &&
                vd.ValueKind == JsonValueKind.String)
            {
                var val = vd.AsStringOrNull();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    _visitorData = val;
                }
            }
        }
        catch
        {
            // Ignore non-JSON or missing visitorData.
        }
    }

    private static string EnsureContextInJsonBody(string requestBodyJson, InnerTubeContext context)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(requestBodyJson) ? "{}" : requestBodyJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("InnerTube request body must be a JSON object.", nameof(requestBodyJson));
        }

        if (doc.RootElement.TryGetProperty("context", out _))
        {
            return requestBodyJson;
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("context");
            JsonSerializer.Serialize(writer, context, InnerTubeJsonContext.Default.InnerTubeContext);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                prop.WriteTo(writer);
            }
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
