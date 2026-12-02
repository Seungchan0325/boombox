using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Storage;

namespace Boombox.InnerTube.Streaming;

public sealed partial class PlayerScriptProvider
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36 Edg/136.0.0.0";

    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Bundle plus load time, published as one reference (a DateTimeOffset alone can tear).</summary>
    private sealed record CachedBundle(PlayerScriptBundle Bundle, DateTimeOffset LoadedAtUtc);

    private CachedBundle? _cached;

    public PlayerScriptProvider(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<PlayerScriptBundle> GetCurrentAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh &&
            Volatile.Read(ref _cached) is { } fresh &&
            DateTimeOffset.UtcNow - fresh.LoadedAtUtc < TimeSpan.FromHours(6))
        {
            return fresh.Bundle;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh &&
                Volatile.Read(ref _cached) is { } rechecked &&
                DateTimeOffset.UtcNow - rechecked.LoadedAtUtc < TimeSpan.FromHours(6))
            {
                return rechecked.Bundle;
            }

            var perfStart = Boombox.Core.PerfLog.Start();
            var scriptUrl = await DiscoverPlayerScriptUrlAsync(cancellationToken).ConfigureAwait(false);
            var discoverMs = Boombox.Core.PerfLog.Ms(perfStart);
            var hashMatch = ScriptHashRegex().Match(scriptUrl);

            // Without a version hash in the URL, key the cache on the URL itself; a fixed "latest"
            // name would keep serving the first script ever downloaded.
            var hash = hashMatch.Success
                ? hashMatch.Groups[1].Value
                : "url-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scriptUrl)))[..16];

            var scriptSource = await LoadOrDownloadScriptAsync(hash, scriptUrl, forceRefresh, cancellationToken)
                .ConfigureAwait(false);

            var sts = ExtractSignatureTimestamp(scriptSource);
            Boombox.Core.PerfLog.Write("Script", $"{hash}: discover {discoverMs}ms, load {Boombox.Core.PerfLog.Ms(perfStart) - discoverMs}ms");
            var bundle = new PlayerScriptBundle(hash, sts, scriptSource);
            Volatile.Write(ref _cached, new CachedBundle(bundle, DateTimeOffset.UtcNow));
            return bundle;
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
        if (!match.Success || ToTrustedScriptUrl(match.Groups[1].Value) is not { } scriptUrl)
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

        return scriptUrl;
    }

    /// <summary>The script is run and cached on disk, so it must come from YouTube or Google over HTTPS.</summary>
    private static string? ToTrustedScriptUrl(string value)
        => Uri.TryCreate(new Uri("https://music.youtube.com/"), value.Replace("\\/", "/"), out var uri) &&
           uri.Scheme == Uri.UriSchemeHttps &&
           (uri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".ytimg.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".gstatic.com", StringComparison.OrdinalIgnoreCase))
            ? uri.AbsoluteUri
            : null;

    private async Task<string> LoadOrDownloadScriptAsync(
        string hash,
        string scriptUrl,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var scriptsDir = Path.Combine(Boombox.Storage.AppDataPaths.GetLocalCacheFolderPath(), "scripts");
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

        // Write to a temp file and rename, so a crash mid-write can't leave a truncated script
        // that later loads from cache.
        var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(tempPath, source, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, cachePath, overwrite: true);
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
