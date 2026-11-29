namespace Boombox.Core;

/// <summary>
/// Tells UI-facing listeners whether the window is visible (04-app-architecture.md §5.3,
/// 02-native-playback.md §6.3). While the window sits in the tray, view models stop marshalling
/// playback/queue events onto the UI thread so background playback causes zero UI wakeups.
/// </summary>
public sealed class UiActivityGate
{
    private int _isActive = 1;

    public bool IsUiActive => Volatile.Read(ref _isActive) == 1;

    /// <summary>Raised (on the caller's thread) after the UI becomes active again.</summary>
    public event EventHandler? Resumed;

    /// <summary>Raised (on the caller's thread) after the UI is suspended.</summary>
    public event EventHandler? Suspended;

    public void Suspend()
    {
        if (Interlocked.Exchange(ref _isActive, 0) == 1)
        {
            Suspended?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Resume()
    {
        if (Interlocked.Exchange(ref _isActive, 1) == 0)
        {
            Resumed?.Invoke(this, EventArgs.Empty);
        }
    }
}
