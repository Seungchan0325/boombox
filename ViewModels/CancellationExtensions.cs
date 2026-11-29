namespace Boombox.ViewModels;

internal static class CancellationExtensions
{
    /// <summary>
    /// Cancels a superseded request without disposing it: the request that owns the source is
    /// still running and disposes it in its own finally block.
    /// </summary>
    public static void CancelQuietly(this CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The owning request already finished.
        }
    }
}
