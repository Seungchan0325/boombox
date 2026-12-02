using System.Globalization;
using System.Text.Json;
using System.Web;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsing;

namespace Boombox.InnerTube.Streaming;

public sealed class WebRemixStreamResolver : IStreamResolver
{
    private readonly InnerTubeClient _client;
    private readonly PlayerScriptProvider _scriptProvider;
    private readonly AcornimaJintDecipher _decipher;
    private readonly IPoTokenProvider _poTokenProvider;
    private readonly Func<bool> _isOpusSupportedProvider;

    public WebRemixStreamResolver(
        InnerTubeClient client,
        PlayerScriptProvider scriptProvider,
        AcornimaJintDecipher decipher,
        IPoTokenProvider poTokenProvider,
        Func<bool> isOpusSupportedProvider)
    {
        _client = client;
        _scriptProvider = scriptProvider;
        _decipher = decipher;
        _poTokenProvider = poTokenProvider;
        _isOpusSupportedProvider = isOpusSupportedProvider;
    }

    public async Task<ResolvedAudioStream> ResolveAsync(
        string videoId,
        AudioQuality quality,
        CodecPreference codecPreference,
        int? exactItag = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var perfStart = Boombox.Core.PerfLog.Start();
        var hashBefore = _scriptProvider.CurrentHash;
        var scriptBundle = await _scriptProvider.GetCurrentAsync(forceRefresh, cancellationToken).ConfigureAwait(false);
        var scriptMs = Boombox.Core.PerfLog.Ms(perfStart);

        // Normal playback attaches an already-minted token (valid for hours) but never spawns the
        // headless WebView2 for one. A retry (forceRefresh after 403/UNPLAYABLE/SABR) mints a token
        // only if none was cached, and re-mints only if the cached one was just used and still failed.
        // If the retry found a newer player script, the old script was the likely cause: try the new
        // one first without the WebView2 (it takes seconds); a further failure comes back here with
        // the same script and mints then.
        var poToken = _poTokenProvider.TryGetCachedToken();
        var scriptChanged = hashBefore is not null && hashBefore != scriptBundle.ScriptHash;
        if (forceRefresh && scriptChanged)
        {
            Boombox.Core.DiagLog.Write("Player", $"Player script changed ({hashBefore} -> {scriptBundle.ScriptHash}); retrying without a new PO token");
        }
        else if (forceRefresh)
        {
            poToken = await _poTokenProvider
                .GetGvsTokenAsync(forceRefresh: poToken is not null, cancellationToken)
                .ConfigureAwait(false) ?? poToken;
        }

        var context = _client.BuildContext();
        var request = new PlayerRequest(
            Context: context,
            VideoId: videoId,
            PlaybackContext: new PlaybackContext(
                new ContentPlaybackContext(scriptBundle.SignatureTimestamp)),
            ServiceIntegrityDimensions: poToken is not null
                ? new ServiceIntegrityDimensions(poToken.Token)
                : null);

        var requestJson = JsonSerializer.Serialize(request, InnerTubeJsonContext.Default.PlayerRequest);
        var playerStart = Boombox.Core.PerfLog.Start();
        var rawResponse = await _client.PostSerializedAsync("player", requestJson, context, cancellationToken)
            .ConfigureAwait(false);
        var playerMs = Boombox.Core.PerfLog.Ms(playerStart);

        using var doc = JsonDocument.Parse(rawResponse);
        var root = doc.RootElement;

        if (root.TryGetProperty("playabilityStatus", out var playability))
        {
            var status = playability.GetStringOrNull("status");
            if (!string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase))
            {
                var reason = playability.GetStringOrNull("reason") ?? status ?? "Unknown playability error";
                throw new InvalidOperationException($"Track '{videoId}' is not playable ({status}): {reason}");
            }
        }

        if (!root.TryGetProperty("streamingData", out var streamingData) ||
            streamingData.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"Track '{videoId}' returned no streamingData.");
        }

        var loudnessDb = ExtractLoudnessDb(root, default);

        if (!streamingData.TryGetProperty("adaptiveFormats", out var adaptiveFormats) ||
            adaptiveFormats.ValueKind != JsonValueKind.Array)
        {
            if (streamingData.GetStringOrNull("serverAbrStreamingUrl") is { Length: > 0 } sabrUrl)
            {
                return new ResolvedAudioStream(
                    VideoId: videoId,
                    Itag: exactItag ?? 0,
                    MimeType: "audio/mp4",
                    ContentLength: 0,
                    Source: new SabrUmpStreamSource(new Uri(sabrUrl)),
                    ExpiresAtUtc: DateTimeOffset.UtcNow.AddHours(6),
                    LoudnessDb: loudnessDb);
            }

            throw new InvalidOperationException($"Track '{videoId}' returned no adaptiveFormats.");
        }

        var selectedFormat = SelectBestAudioFormat(
            adaptiveFormats,
            quality,
            codecPreference,
            _isOpusSupportedProvider(),
            exactItag);

        if (selectedFormat is null)
        {
            throw new InvalidOperationException($"No suitable audio format found for track '{videoId}'.");
        }

        var format = selectedFormat.Value;
        var itag = format.GetInt32OrNull("itag") ?? 0;
        var rawMime = format.GetStringOrNull("mimeType") ?? "audio/mp4";
        var baseMime = rawMime.Split(';')[0].Trim();
        var contentLength = format.GetInt64OrNull("contentLength") ?? 0;
        var bitrate = format.GetInt32OrNull("bitrate");
        loudnessDb = ExtractLoudnessDb(root, format) ?? loudnessDb;

        var initRange = ParseByteRange(format, "initRange");
        var indexRange = ParseByteRange(format, "indexRange");

        var decipherStart = Boombox.Core.PerfLog.Start();
        Uri? streamUrl;
        try
        {
            streamUrl = ResolveFormatUrl(format, scriptBundle, poToken?.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not InvalidOperationException)
        {
            // A script that can't be parsed or run (damaged, or changed beyond the patterns): make it
            // an InvalidOperationException so the engine retries once with a refreshed script.
            throw new InvalidOperationException($"Couldn't decipher the stream URL with player {scriptBundle.ScriptHash}: {ex.Message}", ex);
        }
        Boombox.Core.PerfLog.Write(
            "Play",
            $"{videoId} resolved: script {scriptMs}ms, /player {playerMs}ms, decipher {Boombox.Core.PerfLog.Ms(decipherStart)}ms{(forceRefresh ? " (refresh)" : string.Empty)}");
        if (streamUrl is null)
        {
            if (streamingData.GetStringOrNull("serverAbrStreamingUrl") is { Length: > 0 } sabrUrl)
            {
                return new ResolvedAudioStream(
                    VideoId: videoId,
                    Itag: itag,
                    MimeType: baseMime,
                    ContentLength: contentLength,
                    Source: new SabrUmpStreamSource(new Uri(sabrUrl)),
                    ExpiresAtUtc: DateTimeOffset.UtcNow.AddHours(6),
                    InitRange: initRange,
                    IndexRange: indexRange,
                    LoudnessDb: loudnessDb,
                    BitrateBps: bitrate);
            }

            throw new InvalidOperationException($"Format itag={itag} for '{videoId}' has neither url nor signatureCipher.");
        }

        var expiresAtUtc = ExtractExpiryUtc(streamUrl, streamingData);
        var trackingUrls = ExtractTrackingUrls(root);

        return new ResolvedAudioStream(
            VideoId: videoId,
            Itag: itag,
            MimeType: baseMime,
            ContentLength: contentLength,
            Source: new DirectHttpStreamSource(streamUrl),
            ExpiresAtUtc: expiresAtUtc,
            InitRange: initRange,
            IndexRange: indexRange,
            LoudnessDb: loudnessDb,
            BitrateBps: bitrate,
            TrackingUrls: trackingUrls);
    }

    private static PlaybackTrackingUrls? ExtractTrackingUrls(JsonElement root)
    {
        if (!root.TryGetProperty("playbackTracking", out var tracking) ||
            tracking.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var playbackUrl = tracking.TryNavigate(out var pUrl, "videostatsPlaybackUrl", "baseUrl")
            ? pUrl.AsStringOrNull()
            : null;
        var watchtimeUrl = tracking.TryNavigate(out var wUrl, "videostatsWatchtimeUrl", "baseUrl")
            ? wUrl.AsStringOrNull()
            : null;

        return string.IsNullOrWhiteSpace(playbackUrl) && string.IsNullOrWhiteSpace(watchtimeUrl)
            ? null
            : new PlaybackTrackingUrls(playbackUrl, watchtimeUrl);
    }

    private Uri? ResolveFormatUrl(JsonElement format, PlayerScriptBundle scriptBundle, string? poToken)
    {
        string? rawUrl = format.GetStringOrNull("url");
        if (string.IsNullOrEmpty(rawUrl))
        {
            var cipherText = format.GetStringOrNull("signatureCipher") ?? format.GetStringOrNull("cipher");
            if (string.IsNullOrEmpty(cipherText))
            {
                return null;
            }

            var parsedCipher = HttpUtility.ParseQueryString(cipherText);
            var baseUrl = parsedCipher["url"];
            var encryptedSig = parsedCipher["s"];
            var sigParam = parsedCipher["sp"] ?? "signature";

            if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(encryptedSig))
            {
                return null;
            }

            var decryptedSig = _decipher.DecipherSignature(scriptBundle, encryptedSig);
            var separator = baseUrl.Contains('?') ? '&' : '?';
            rawUrl = $"{baseUrl}{separator}{Uri.EscapeDataString(sigParam)}={Uri.EscapeDataString(decryptedSig)}";
        }

        return new Uri(RewriteStreamQuery(rawUrl, nValue => _decipher.TransformNParameter(scriptBundle, nValue), poToken));
    }

    /// <summary>
    /// Replaces only the <c>n</c> parameter and appends <c>pot</c>, leaving every other parameter
    /// byte-for-byte as the server sent it. Round-tripping the query through ParseQueryString
    /// re-encodes signed parameters (e.g. "+" vs "%20", hex case), which can turn a valid
    /// signed URL into a 403.
    /// </summary>
    internal static string RewriteStreamQuery(string rawUrl, Func<string, string?> transformN, string? poToken)
    {
        var fragmentIndex = rawUrl.IndexOf('#');
        var fragment = fragmentIndex >= 0 ? rawUrl[fragmentIndex..] : string.Empty;
        var withoutFragment = fragmentIndex >= 0 ? rawUrl[..fragmentIndex] : rawUrl;

        var queryIndex = withoutFragment.IndexOf('?');
        var basePart = queryIndex >= 0 ? withoutFragment[..queryIndex] : withoutFragment;
        var query = queryIndex >= 0 ? withoutFragment[(queryIndex + 1)..] : string.Empty;

        var parts = query.Length > 0 ? query.Split('&').ToList() : [];
        var hasPot = false;
        for (var i = 0; i < parts.Count; i++)
        {
            var eq = parts[i].IndexOf('=');
            var key = eq >= 0 ? parts[i][..eq] : parts[i];
            if (key == "pot")
            {
                hasPot = true;
            }
            else if (key == "n" && eq >= 0)
            {
                var original = Uri.UnescapeDataString(parts[i][(eq + 1)..]);
                var transformed = original.Length > 0 ? transformN(original) : null;
                if (!string.IsNullOrEmpty(transformed) && transformed != original)
                {
                    parts[i] = "n=" + Uri.EscapeDataString(transformed);
                }
            }
        }

        if (!string.IsNullOrEmpty(poToken) && !hasPot)
        {
            parts.Add("pot=" + Uri.EscapeDataString(poToken));
        }

        return parts.Count > 0
            ? $"{basePart}?{string.Join('&', parts)}{fragment}"
            : basePart + fragment;
    }

    private static JsonElement? SelectBestAudioFormat(
        JsonElement adaptiveFormats,
        AudioQuality quality,
        CodecPreference codecPreference,
        bool isOpusSupported,
        int? exactItag)
    {
        var audioFormats = new List<JsonElement>();
        foreach (var fmt in adaptiveFormats.EnumerateArray())
        {
            var mime = fmt.GetStringOrNull("mimeType");
            if (mime is null || !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Prefer default audio track when multi-language tracks exist.
            if (fmt.TryGetProperty("audioTrack", out var trackObj) &&
                trackObj.TryGetProperty("audioIsDefault", out var isDefaultProp) &&
                isDefaultProp.ValueKind == JsonValueKind.False)
            {
                continue;
            }

            audioFormats.Add(fmt);
        }

        if (audioFormats.Count == 0)
        {
            foreach (var fmt in adaptiveFormats.EnumerateArray())
            {
                var mime = fmt.GetStringOrNull("mimeType");
                if (mime is not null && mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                {
                    audioFormats.Add(fmt);
                }
            }
        }

        if (audioFormats.Count == 0)
        {
            return null;
        }

        if (exactItag.HasValue)
        {
            foreach (var fmt in audioFormats)
            {
                if (fmt.GetInt32OrNull("itag") == exactItag.Value)
                {
                    return fmt;
                }
            }
        }

        var priority = AudioFormatPriority.GetItags(new StreamProfile(quality, codecPreference, isOpusSupported));

        foreach (var targetItag in priority)
        {
            foreach (var fmt in audioFormats)
            {
                if (fmt.GetInt32OrNull("itag") == targetItag)
                {
                    return fmt;
                }
            }
        }

        // Final fallback: highest bitrate playable audio format.
        return audioFormats
            .Where(fmt => isOpusSupported || !(fmt.GetStringOrNull("mimeType")?.Contains("webm", StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderByDescending(static fmt => fmt.GetInt32OrNull("bitrate") ?? 0)
            .Cast<JsonElement?>()
            .FirstOrDefault()
            ?? audioFormats[0];
    }

    private static double? ExtractLoudnessDb(JsonElement root, JsonElement selectedFormat)
    {
        if (selectedFormat.ValueKind == JsonValueKind.Object)
        {
            var fmtLoudness = selectedFormat.GetDoubleOrNull("loudnessDb");
            if (fmtLoudness.HasValue)
            {
                return fmtLoudness;
            }
        }

        if (root.TryNavigate(out var cfgLoudness, "playerConfig", "audioConfig", "loudnessDb") &&
            cfgLoudness.ValueKind == JsonValueKind.Number &&
            cfgLoudness.TryGetDouble(out var value))
        {
            return value;
        }

        return null;
    }

    private static ByteRange? ParseByteRange(JsonElement format, string propertyName)
    {
        if (!format.TryGetProperty(propertyName, out var rangeObj) || rangeObj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var start = rangeObj.GetInt64OrNull("start");
        var end = rangeObj.GetInt64OrNull("end");
        return start.HasValue && end.HasValue && end.Value >= start.Value
            ? new ByteRange(start.Value, end.Value)
            : null;
    }

    private static DateTimeOffset ExtractExpiryUtc(Uri url, JsonElement streamingData)
    {
        var query = HttpUtility.ParseQueryString(url.Query);
        if (long.TryParse(query["expire"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var expireUnix) &&
            expireUnix > 0)
        {
            return DateTimeOffset.FromUnixTimeSeconds(expireUnix);
        }

        var expiresInSec = streamingData.GetInt64OrNull("expiresInSeconds");
        return expiresInSec is > 0
            ? DateTimeOffset.UtcNow.AddSeconds(expiresInSec.Value)
            : DateTimeOffset.UtcNow.AddHours(6);
    }
}
