using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Boombox.InnerTube.Lyrics;

/// <summary>
/// LRCLIB (https://lrclib.net) lookups. LRCLIB is a free community service: requests carry an
/// identifying User-Agent as its docs ask, at most two run at once, and callers check the SQLite
/// cache first. No cookies or account data are sent.
/// </summary>
public sealed partial class LrcLibClient : IDisposable
{
    private const string UserAgent = "boombox/1.0 (Windows desktop music player; lyrics lookup)";

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(2, 2);

    public LrcLibClient()
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        })
        {
            BaseAddress = new Uri("https://lrclib.net/"),
            Timeout = TimeSpan.FromSeconds(5)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>Exact match (<c>/api/get</c>); null on 404.</summary>
    public async Task<LrcLibRecord?> GetAsync(string trackName, string artistName, string? albumName, int durationSeconds, CancellationToken cancellationToken)
    {
        var query = $"api/get?track_name={Uri.EscapeDataString(trackName)}" +
                    $"&artist_name={Uri.EscapeDataString(artistName)}" +
                    (string.IsNullOrWhiteSpace(albumName) ? string.Empty : $"&album_name={Uri.EscapeDataString(albumName)}") +
                    $"&duration={durationSeconds.ToString(CultureInfo.InvariantCulture)}";

        var json = await SendAsync(query, cancellationToken).ConfigureAwait(false);
        return json is null ? null : JsonSerializer.Deserialize(json, LyricsJsonContext.Default.LrcLibRecord);
    }

    /// <summary>Fuzzy search (<c>/api/search</c>).</summary>
    public async Task<IReadOnlyList<LrcLibRecord>> SearchAsync(string trackName, string artistName, CancellationToken cancellationToken)
    {
        var query = $"api/search?track_name={Uri.EscapeDataString(trackName)}&artist_name={Uri.EscapeDataString(artistName)}";
        var json = await SendAsync(query, cancellationToken).ConfigureAwait(false);
        return json is null
            ? []
            : JsonSerializer.Deserialize(json, LyricsJsonContext.Default.ListLrcLibRecord) ?? [];
    }

    private async Task<string?> SendAsync(string relativeUri, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var response = await _http.GetAsync(relativeUri, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}
