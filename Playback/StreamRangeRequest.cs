using System.Net.Http.Headers;
using Boombox.Core.Models;

namespace Boombox.Playback;

/// <summary>Builds the audio Range requests used by both streaming and offline downloads.</summary>
internal static class StreamRangeRequest
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36 Edg/136.0.0.0";

    public static HttpRequestMessage Create(DirectHttpStreamSource source, long start, long end)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, source.Url);
        if (source.Headers is { Count: > 0 } extraHeaders)
        {
            foreach (var (name, value) in extraHeaders)
            {
                req.Headers.TryAddWithoutValidation(name, value);
            }
        }

        req.Headers.Range = new RangeHeaderValue(start, end);
        if (!req.Headers.Contains("User-Agent"))
        {
            req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        }

        if (!req.Headers.Contains("Origin"))
        {
            req.Headers.TryAddWithoutValidation("Origin", "https://music.youtube.com");
        }

        if (req.Headers.Referrer is null)
        {
            req.Headers.TryAddWithoutValidation("Referer", "https://music.youtube.com/");
        }

        return req;
    }
}
