namespace Boombox.Integration;

public enum WindowLifecycleState
{
    Active,
    TrayStage1Hidden,
    TrayStage2Unloaded
}

/// <summary>
/// Pure state machine for the two-stage tray power saving (04-app-architecture.md §5.3):
/// Active → (close / hide) → Stage 1 hidden → (60 s idle) → Stage 2 unloaded → (restore) → Active.
/// Holds no UI types so the transitions are unit-testable; <see cref="IdleMemoryController"/> drives it.
/// </summary>
public sealed class TrayLifecycle
{
    public static readonly TimeSpan DefaultStage2Delay = TimeSpan.FromSeconds(60);

    public TrayLifecycle(TimeSpan? stage2Delay = null)
    {
        Stage2Delay = stage2Delay is { } delay && delay > TimeSpan.Zero ? delay : DefaultStage2Delay;
    }

    public TimeSpan Stage2Delay { get; }
    public WindowLifecycleState State { get; private set; } = WindowLifecycleState.Active;
    public DateTimeOffset? HiddenAtUtc { get; private set; }

    public bool IsHidden => State != WindowLifecycleState.Active;

    /// <summary>Moves Active → Stage 1. Returns false if the window was already hidden.</summary>
    public bool Hide(DateTimeOffset nowUtc)
    {
        if (State != WindowLifecycleState.Active)
        {
            return false;
        }

        State = WindowLifecycleState.TrayStage1Hidden;
        HiddenAtUtc = nowUtc;
        return true;
    }

    public TimeSpan RemainingUntilStage2(DateTimeOffset nowUtc)
    {
        if (State != WindowLifecycleState.TrayStage1Hidden || HiddenAtUtc is not { } hiddenAt)
        {
            return Timeout.InfiniteTimeSpan;
        }

        var remaining = Stage2Delay - (nowUtc - hiddenAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public bool ShouldEnterStage2(DateTimeOffset nowUtc)
        => State == WindowLifecycleState.TrayStage1Hidden && RemainingUntilStage2(nowUtc) == TimeSpan.Zero;

    /// <summary>Moves Stage 1 → Stage 2. Returns false when not in Stage 1.</summary>
    public bool MarkStage2Unloaded()
    {
        if (State != WindowLifecycleState.TrayStage1Hidden)
        {
            return false;
        }

        State = WindowLifecycleState.TrayStage2Unloaded;
        return true;
    }

    /// <summary>Returns to Active and reports the state it left, so the caller knows whether to rebuild the UI.</summary>
    public WindowLifecycleState Restore()
    {
        var previous = State;
        State = WindowLifecycleState.Active;
        HiddenAtUtc = null;
        return previous;
    }
}
