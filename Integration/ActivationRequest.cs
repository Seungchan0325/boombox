namespace Boombox.Integration;

public enum ActivationRequestKind
{
    Launch,
    AppNotification,
    StartupTask,
    Other
}

/// <summary>
/// What an activation asked for, copied out of its <c>AppActivationArguments</c>. A redirected
/// activation's arguments live in the launching instance, which exits once the redirect is done:
/// read later (on the UI thread), every property call fails with RPC_S_CALL_FAILED, and inside a
/// dispatcher callback that ends the app. So they're read while that instance still waits.
/// </summary>
public sealed record ActivationRequest(
    ActivationRequestKind Kind,
    string? LaunchArguments = null,
    IDictionary<string, string>? NotificationArguments = null)
{
    /// <summary>A launch without arguments: the user started the app again.</summary>
    public static ActivationRequest PlainLaunch { get; } = new(ActivationRequestKind.Launch);

    /// <summary>
    /// Runs <paramref name="read"/>; if the arguments can't be read (their instance is gone),
    /// treats the activation as a plain launch, which brings the window back.
    /// </summary>
    public static ActivationRequest Capture(Func<ActivationRequest> read, Action<Exception>? onFailure = null)
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            onFailure?.Invoke(ex);
            return PlainLaunch;
        }
    }
}
