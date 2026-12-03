using System.Net;
using Boombox.Core.Abstractions;

namespace Boombox.Auth;

public sealed partial class InnerTubeAuthHandler : DelegatingHandler
{
    private static readonly Uri MusicOrigin = new("https://music.youtube.com");
    private readonly IAuthSessionProvider _authSession;

    public InnerTubeAuthHandler(IAuthSessionProvider authSession)
        : base(new SocketsHttpHandler
        {
            UseCookies = false,

            // Cookies are added by hand, and HttpClient keeps a hand-added Cookie header on
            // redirects to other hosts. Redirects are followed in SendAsync instead, with the
            // headers rebuilt for each hop.
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            EnableMultipleHttp2Connections = true
        })
    {
        _authSession = authSession;
    }

    private const int MaxRedirects = 5;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var manager = _authSession as AuthSessionManager;
        var generation = manager?.SessionGeneration;

        var current = request;
        for (var hop = 0; ; hop++)
        {
            await ApplyAuthHeadersAsync(current, cancellationToken).ConfigureAwait(false);
            var response = await base.SendAsync(current, cancellationToken).ConfigureAwait(false);

            var uri = current.RequestUri;
            if (uri is not null &&
                IsAuthenticatedTarget(uri) &&
                response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                if (manager is not null)
                {
                    await manager.MergeResponseCookiesAsync(uri, setCookies, generation, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await _authSession.MergeResponseCookiesAsync(uri, setCookies, cancellationToken).ConfigureAwait(false);
                }
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized &&
                manager is not null &&
                generation == manager.SessionGeneration)
            {
                manager.NotifySessionInvalidated();
            }

            if (hop >= MaxRedirects || !TryCreateRedirect(current, response, out var next))
            {
                return response;
            }

            // Intermediate requests are not disposed: a 307/308 hop shares the original content.
            response.Dispose();
            current = next;
        }
    }

    private async Task ApplyAuthHeadersAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Remove("Cookie");
        request.Headers.Remove("Authorization");

        var uri = request.RequestUri;
        if (uri is null || !IsAuthenticatedTarget(uri))
        {
            return;
        }

        var cookieHeader = await _authSession.BuildCookieHeaderAsync(uri, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(cookieHeader))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }

        if (IsYouTubeMusicApiHost(uri.Host))
        {
            var authHeader = await _authSession.BuildAuthorizationHeaderAsync(MusicOrigin, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(authHeader))
            {
                request.Headers.TryAddWithoutValidation("Authorization", authHeader);
            }

            if (!request.Headers.Contains("X-Goog-AuthUser"))
            {
                request.Headers.TryAddWithoutValidation("X-Goog-AuthUser", "0");
            }

            if (!request.Headers.Contains("X-YouTube-Bootstrap-Logged-In"))
            {
                request.Headers.TryAddWithoutValidation("X-YouTube-Bootstrap-Logged-In", "true");
            }
        }
    }

    private static bool TryCreateRedirect(
        HttpRequestMessage request,
        HttpResponseMessage response,
        out HttpRequestMessage next)
    {
        next = null!;
        var status = (int)response.StatusCode;
        if (status is not (301 or 302 or 303 or 307 or 308) ||
            response.Headers.Location is not { } location ||
            request.RequestUri is not { } from)
        {
            return false;
        }

        var target = location.IsAbsoluteUri ? location : new Uri(from, location);
        if (target.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        // 307/308 keep method and body; the others become a GET without a body.
        var keepMethod = status is 307 or 308;
        next = new HttpRequestMessage(keepMethod ? request.Method : HttpMethod.Get, target)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
            Content = keepMethod ? request.Content : null
        };

        foreach (var header in request.Headers)
        {
            // Auth headers are rebuilt for the new host by ApplyAuthHeadersAsync (or dropped).
            if (header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("X-Goog-AuthUser", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("X-YouTube-Bootstrap-Logged-In", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            next.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return true;
    }

    /// <summary>Hosts that receive session cookies: HTTPS youtube.com / google.com only (not googlevideo.com).</summary>
    private static bool IsAuthenticatedTarget(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps && IsGoogleOrYouTubeHost(uri.Host);

    private static bool IsGoogleOrYouTubeHost(string host)
        => host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
           || host.Equals("google.com", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsYouTubeMusicApiHost(string host)
        => host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase)
           || host.Equals("www.youtube.com", StringComparison.OrdinalIgnoreCase);
}
