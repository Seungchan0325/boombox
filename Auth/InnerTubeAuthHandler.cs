using System.Net;
using Boombox.Core.Abstractions;

namespace Boombox.Auth;

public sealed class InnerTubeAuthHandler : DelegatingHandler
{
    private static readonly Uri MusicOrigin = new("https://music.youtube.com");
    private readonly IAuthSessionProvider _authSession;

    public InnerTubeAuthHandler(IAuthSessionProvider authSession)
        : base(new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            EnableMultipleHttp2Connections = true
        })
    {
        _authSession = authSession;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var uri = request.RequestUri;
        if (uri is not null && IsGoogleOrYouTubeHost(uri.Host))
        {
            var cookieHeader = await _authSession.BuildCookieHeaderAsync(uri, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                request.Headers.Remove("Cookie");
                request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            }

            if (IsYouTubeMusicApiHost(uri.Host))
            {
                var authHeader = await _authSession.BuildAuthorizationHeaderAsync(MusicOrigin, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(authHeader))
                {
                    request.Headers.Remove("Authorization");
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

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (uri is not null &&
            IsGoogleOrYouTubeHost(uri.Host) &&
            response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            await _authSession.MergeResponseCookiesAsync(uri, setCookies, cancellationToken).ConfigureAwait(false);
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized &&
            _authSession is AuthSessionManager manager)
        {
            manager.NotifySessionInvalidated();
        }

        return response;
    }

    private static bool IsGoogleOrYouTubeHost(string host)
        => host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
           || host.Equals("google.com", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsYouTubeMusicApiHost(string host)
        => host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase)
           || host.Equals("www.youtube.com", StringComparison.OrdinalIgnoreCase);
}
