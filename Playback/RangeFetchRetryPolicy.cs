using System.Net;

namespace Boombox.Playback;

/// <summary>
/// Which failed range GETs of a stream chunk are worth sending again. They are idempotent, so a
/// dropped connection, a timeout or a server hiccup (5xx, 408, 429) is retried a couple of times
/// with a growing pause, instead of one network blip ending the track. Answers that won't change
/// (other 4xx, including a 403 that persists after the URL refresh) and cancellation are not.
/// </summary>
public static class RangeFetchRetryPolicy
{
    /// <summary>Retries after the first try, so at most 1 + this many requests per chunk.</summary>
    public const int MaxRetries = 2;

    public static bool ShouldRetry(Exception error, int retriesSoFar, CancellationToken disposeToken)
        => retriesSoFar < MaxRetries && !disposeToken.IsCancellationRequested && IsTransient(error);

    public static bool IsTransient(Exception error) => error switch
    {
        // HttpClient.Timeout (the caller's own cancellation is ruled out by ShouldRetry).
        TaskCanceledException { InnerException: TimeoutException } => true,
        OperationCanceledException => false,
        HttpRequestException { StatusCode: { } status } => IsTransientStatus(status),
        HttpRequestException => true, // No status: connection failed or the body came back short.
        IOException => true,
        _ => false
    };

    public static bool IsTransientStatus(HttpStatusCode status)
        => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    /// <summary>Pause before retry number <paramref name="retriesSoFar"/> + 1: 0.4 s, then 1.2 s.</summary>
    public static TimeSpan Delay(int retriesSoFar)
        => TimeSpan.FromMilliseconds(400 * Math.Pow(3, Math.Max(0, retriesSoFar)));
}
