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
    private int _backgroundRefreshRunning;
    private long _nextBackgroundAttemptTicks;

    private static readonly TimeSpan RecheckAfter = TimeSpan.FromHours(6);

    // After a failed background check (offline, captive portal): don't try again on every song.
    private static readonly TimeSpan BackgroundRetryDelay = TimeSpan.FromMinutes(5);

    /// <summary>The hash of the script in use, if one is loaded.</summary>
    public string? CurrentHash => Volatile.Read(ref _cached)?.Bundle.ScriptHash;

    /// <summary>A different script was loaded (raised on a background thread).</summary>
    public event EventHandler<PlayerScriptBundle>? ScriptChanged;

    public PlayerScriptProvider(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    /// <summary>
    /// The current player script. Without <paramref name="forceRefresh"/> this doesn't wait for
    /// YouTube when a script is already known: the one in memory, or after a restart the one
    /// remembered on disk, is returned and the current URL is checked in the background (on
    /// start, and again every 6 hours). A stale script still recovers: a 403 makes the stream ask
    /// again with forceRefresh, which checks before returning.
    /// </summary>
    public async Task<PlayerScriptBundle> GetCurrentAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh && Volatile.Read(ref _cached) is { } known)
        {
            if (DateTimeOffset.UtcNow - known.LoadedAtUtc >= RecheckAfter)
            {
                StartBackgroundRefresh();
            }

            return known.Bundle;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh)
            {
                if (Volatile.Read(ref _cached) is { } rechecked)
                {
                    return rechecked.Bundle;
                }

                if (await TryLoadRememberedAsync(cancellationToken).ConfigureAwait(false) is { } remembered)
                {
                    StartBackgroundRefresh();
                    return remembered;
                }
            }

            return await DiscoverAndLoadAsync(forceRefresh, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PlayerScriptBundle> DiscoverAndLoadAsync(bool forceDownload, CancellationToken cancellationToken)
    {
        var perfStart = Boombox.Core.PerfLog.Start();
        var scriptUrl = await DiscoverPlayerScriptUrlAsync(cancellationToken).ConfigureAwait(false);
        var discoverMs = Boombox.Core.PerfLog.Ms(perfStart);
        var hashMatch = ScriptHashRegex().Match(scriptUrl);

        // Without a version hash in the URL, key the cache on the URL itself; a fixed "latest"
        // name would keep serving the first script ever downloaded.
        var hash = hashMatch.Success
            ? hashMatch.Groups[1].Value
            : "url-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scriptUrl)))[..16];

        if (!forceDownload && Volatile.Read(ref _cached) is { } current && current.Bundle.ScriptHash == hash)
        {
            // Unchanged: keep the loaded script and start the 6 hours again.
            Volatile.Write(ref _cached, current with { LoadedAtUtc = DateTimeOffset.UtcNow });
            Boombox.Core.PerfLog.Write("Script", $"{hash}: still current (discover {discoverMs}ms)");
            return current.Bundle;
        }

        var bundle = (forceDownload ? null : TryBundleFromSavedSnippets(hash))
            ?? await LoadOrDownloadBundleAsync(hash, scriptUrl, forceDownload, cancellationToken).ConfigureAwait(false);
        Boombox.Core.PerfLog.Write("Script", $"{hash}: discover {discoverMs}ms, load {Boombox.Core.PerfLog.Ms(perfStart) - discoverMs}ms");
        var previous = Volatile.Read(ref _cached);
        Volatile.Write(ref _cached, new CachedBundle(bundle, DateTimeOffset.UtcNow));
        PlayerScriptMemo.Write(ScriptsDirectory(), new PlayerScriptMemo.Entry(hash, scriptUrl));
        if (previous is not null && previous.Bundle.ScriptHash != hash)
        {
            ScriptChanged?.Invoke(this, bundle);
        }

        return bundle;
    }

    /// <summary>The script found on an earlier run, if it is still cached. Marked as due a check.</summary>
    private async Task<PlayerScriptBundle?> TryLoadRememberedAsync(CancellationToken cancellationToken)
    {
        var dir = ScriptsDirectory();
        if (PlayerScriptMemo.Read(dir) is not { } entry)
        {
            return null;
        }

        try
        {
            var bundle = TryBundleFromSavedSnippets(entry.Hash);
            if (bundle is null)
            {
                var path = PlayerScriptMemo.ScriptPath(dir, entry.Hash);
                var source = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                if (!PlayerScriptMemo.IsUsableScript(source))
                {
                    Boombox.Core.DiagLog.Write("Script", $"Remembered script {entry.Hash} is damaged; downloading it again");
                    TryDelete(path);
                    return null;
                }

                bundle = CreateBundle(entry.Hash, ExtractSignatureTimestamp(source), source.Length, bypassSnippetCache: false);
            }

            // Loaded "long ago" so it counts as due a check until the background refresh confirms it.
            Volatile.Write(ref _cached, new CachedBundle(bundle, DateTimeOffset.MinValue));
            Boombox.Core.PerfLog.Write("Script", $"{entry.Hash}: remembered from the last run");
            return bundle;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// A bundle for a cached script whose snippets were saved by an earlier run: its timestamp and
    /// length come from the snippet file, so base.js isn't read at all.
    /// </summary>
    private static PlayerScriptBundle? TryBundleFromSavedSnippets(string hash)
    {
        var dir = ScriptsDirectory();
        if (!File.Exists(PlayerScriptMemo.ScriptPath(dir, hash)) ||
            DecipherSnippetCache.Read(dir, hash, AcornimaJintDecipher.ExtractorVersion) is not { } saved)
        {
            return null;
        }

        return CreateBundle(hash, saved.SignatureTimestamp, saved.SourceLength, bypassSnippetCache: false);
    }

    /// <summary>
    /// The bundle reads the script from its cache file only when the decipherer has to parse it,
    /// so the 2.7 MB text isn't kept in memory for the life of the process.
    /// </summary>
    private static PlayerScriptBundle CreateBundle(string hash, int signatureTimestamp, int sourceLength, bool bypassSnippetCache)
    {
        var dir = ScriptsDirectory();
        var path = PlayerScriptMemo.ScriptPath(dir, hash);
        return new PlayerScriptBundle(
            hash,
            signatureTimestamp,
            sourceLength,
            () => ReadCachedScript(hash, path),
            dir,
            bypassSnippetCache);
    }

    private static string ReadCachedScript(string hash, string path)
    {
        string source;
        try
        {
            source = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retryable: the playback engine asks again with forceRefresh, which downloads it.
            throw new InvalidOperationException($"Couldn't read player {hash}: {ex.Message}", ex);
        }

        if (!PlayerScriptMemo.IsUsableScript(source))
        {
            Boombox.Core.DiagLog.Write("Script", $"Cached script {hash} is damaged; it will be downloaded again");
            TryDelete(path);
            throw new InvalidOperationException($"Player {hash} is damaged on disk.");
        }

        return source;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Overwritten by the next download anyway.
        }
    }

    /// <summary>Asks YouTube for the current script without making anyone wait for it.</summary>
    private void StartBackgroundRefresh()
    {
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _nextBackgroundAttemptTicks) ||
            Interlocked.Exchange(ref _backgroundRefreshRunning, 1) == 1)
        {
            return;
        }

        // Not under _gate: a slow or hanging request must not hold up a playback that needs a
        // forced refresh. Each step publishes atomically (_cached, files moved into place).
        _ = Task.Run(async () =>
        {
            try
            {
                await DiscoverAndLoadAsync(forceDownload: false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Offline or YouTube unreachable: keep the known script and try again later.
                Interlocked.Exchange(ref _nextBackgroundAttemptTicks, (DateTime.UtcNow + BackgroundRetryDelay).Ticks);
                Boombox.Core.DiagLog.Write("Script", $"Background check failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _backgroundRefreshRunning, 0);
            }
        });
    }

    private static string ScriptsDirectory()
        => Path.Combine(Boombox.Storage.AppDataPaths.GetLocalCacheFolderPath(), "scripts");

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

    /// <summary>Reads or downloads the script once for its timestamp and length, then lets the text go.</summary>
    private async Task<PlayerScriptBundle> LoadOrDownloadBundleAsync(
        string hash,
        string scriptUrl,
        bool forceDownload,
        CancellationToken cancellationToken)
    {
        var source = await LoadOrDownloadScriptAsync(hash, scriptUrl, forceDownload, cancellationToken).ConfigureAwait(false);
        return CreateBundle(hash, ExtractSignatureTimestamp(source), source.Length, bypassSnippetCache: forceDownload);
    }

    private async Task<string> LoadOrDownloadScriptAsync(
        string hash,
        string scriptUrl,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var scriptsDir = ScriptsDirectory();
        Directory.CreateDirectory(scriptsDir);
        var cachePath = PlayerScriptMemo.ScriptPath(scriptsDir, hash);

        if (!forceRefresh && File.Exists(cachePath))
        {
            var cached = await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
            if (PlayerScriptMemo.IsUsableScript(cached))
            {
                return cached;
            }

            Boombox.Core.DiagLog.Write("Script", $"Cached script {hash} is damaged; downloading it again");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, scriptUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        using var res = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        var source = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!PlayerScriptMemo.IsUsableScript(source))
        {
            throw new InvalidOperationException($"The player script from {scriptUrl} doesn't look like one ({source.Length} characters).");
        }

        // Write to a temp file and rename, so a crash mid-write can't leave a truncated script
        // that later loads from cache.
        var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(tempPath, source, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, cachePath, overwrite: true);
        PruneOldScripts(scriptsDir, keepCount: 2);
        DecipherSnippetCache.PruneOrphans(scriptsDir);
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
