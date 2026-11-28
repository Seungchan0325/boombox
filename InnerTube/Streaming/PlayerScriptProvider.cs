using System.Globalization;
using System.Text.RegularExpressions;
using Windows.Storage;

namespace Boombox.InnerTube.Streaming;

public sealed record PlayerScriptBundle(
    string ScriptHash,
    int SignatureTimestamp,
    string ScriptSource);

public sealed partial class PlayerScriptProvider
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36 Edg/136.0.0.0";

    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private PlayerScriptBundle? _cached;
    private DateTimeOffset _cachedAtUtc;

    public PlayerScriptProvider(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<PlayerScriptBundle> GetCurrentAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh &&
            _cached is not null &&
            DateTimeOffset.UtcNow - _cachedAtUtc < TimeSpan.FromHours(6))
        {
            return _cached;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh &&
                _cached is not null &&
                DateTimeOffset.UtcNow - _cachedAtUtc < TimeSpan.FromHours(6))
            {
                return _cached;
            }

            var scriptUrl = await DiscoverPlayerScriptUrlAsync(cancellationToken).ConfigureAwait(false);
            var hashMatch = ScriptHashRegex().Match(scriptUrl);
            var hash = hashMatch.Success ? hashMatch.Groups[1].Value : "latest";

            var scriptSource = await LoadOrDownloadScriptAsync(hash, scriptUrl, forceRefresh, cancellationToken)
                .ConfigureAwait(false);

            var sts = ExtractSignatureTimestamp(scriptSource);
            _cached = new PlayerScriptBundle(hash, sts, scriptSource);
            _cachedAtUtc = DateTimeOffset.UtcNow;
            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> DiscoverPlayerScriptUrlAsync(CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://music.youtube.com/");
        req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);

        using var res = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        var html = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        var match = PlayerJsUrlRegex().Match(html);
        if (!match.Success)
        {
            // Fallback: fetch standard YouTube iframe API page which always references base.js
            using var fallbackReq = new HttpRequestMessage(HttpMethod.Get, "https://www.youtube.com/iframe_api");
            fallbackReq.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
            using var fallbackRes = await _httpClient.SendAsync(fallbackReq, cancellationToken).ConfigureAwait(false);
            fallbackRes.EnsureSuccessStatusCode();
            var iframeJs = await fallbackRes.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            var hashMatch = IframePlayerHashRegex().Match(iframeJs);
            if (!hashMatch.Success)
            {
                throw new InvalidOperationException("Failed to locate YouTube player base.js URL.");
            }

            return $"https://www.youtube.com/s/player/{hashMatch.Groups[1].Value}/player_ias.vflset/en_US/base.js";
        }

        var path = match.Groups[1].Value.Replace("\\/", "/");
        return path.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? path
            : $"https://music.youtube.com{path}";
    }

    private async Task<string> LoadOrDownloadScriptAsync(
        string hash,
        string scriptUrl,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var scriptsDir = Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "scripts");
        Directory.CreateDirectory(scriptsDir);
        var cachePath = Path.Combine(scriptsDir, $"player_{hash}.js");

        if (!forceRefresh && File.Exists(cachePath))
        {
            return await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, scriptUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        using var res = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        var source = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        await File.WriteAllTextAsync(cachePath, source, cancellationToken).ConfigureAwait(false);
        PruneOldScripts(scriptsDir, keepCount: 2);
        return source;
    }

    private static void PruneOldScripts(string scriptsDir, int keepCount)
    {
        try
        {
            var files = new DirectoryInfo(scriptsDir)
                .GetFiles("player_*.js")
                .OrderByDescending(static f => f.LastWriteTimeUtc)
                .Skip(keepCount);

            foreach (var oldFile in files)
            {
                try { oldFile.Delete(); } catch { }
            }
        }
        catch
        {
            // Non-fatal cache cleanup.
        }
    }

    private static int ExtractSignatureTimestamp(string scriptSource)
    {
        var match = SignatureTimestampRegex().Match(scriptSource);
        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sts))
        {
            return sts;
        }

        return 0;
    }

    [GeneratedRegex(@"(?:""jsUrl""|src)\s*[:=]\s*""((?:https?:\\?/\\?/[^""]+)?\\?/s\\?/player\\?/[^""]+?base\.js)""", RegexOptions.Compiled)]
    private static partial Regex PlayerJsUrlRegex();

    [GeneratedRegex("""/s/player/([a-zA-Z0-9_-]+)/""", RegexOptions.Compiled)]
    private static partial Regex ScriptHashRegex();

    [GeneratedRegex("""\\\/s\\\/player\\\/([a-zA-Z0-9_-]+)\\\/""", RegexOptions.Compiled)]
    private static partial Regex IframePlayerHashRegex();

    [GeneratedRegex("""signatureTimestamp\s*:\s*(\d+)""", RegexOptions.Compiled)]
    private static partial Regex SignatureTimestampRegex();
}
