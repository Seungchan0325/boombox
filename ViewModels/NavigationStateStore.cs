namespace Boombox.ViewModels;

public sealed record NavigationEntrySnapshot(Type PageType, object? Parameter);

/// <summary>Where the user was when the shell was unloaded: current page, back stack and scroll offset.</summary>
public sealed record NavigationSnapshot(
    NavigationEntrySnapshot Current,
    IReadOnlyList<NavigationEntrySnapshot> BackStack,
    double VerticalOffset);

/// <summary>
/// Holds the navigation snapshot taken before the Stage 2 tray unload (04-app-architecture.md §5.3)
/// so the rebuilt shell can reopen the same page, back stack and scroll position.
/// Page parameters are plain records, so the snapshot keeps them by reference — no serialization.
/// </summary>
public sealed class NavigationStateStore
{
    /// <summary>Matches the navigation history depth a user can realistically walk back through.</summary>
    public const int MaxBackStackEntries = 24;

    private NavigationSnapshot? _pending;

    public bool HasPendingSnapshot => _pending is not null;

    public void Save(NavigationEntrySnapshot current, IEnumerable<NavigationEntrySnapshot> backStack, double verticalOffset)
    {
        var entries = backStack.ToList();
        if (entries.Count > MaxBackStackEntries)
        {
            // Keep the most recent entries (the end of the back stack is the previous page).
            entries = entries.GetRange(entries.Count - MaxBackStackEntries, MaxBackStackEntries);
        }

        var offset = double.IsFinite(verticalOffset) && verticalOffset > 0 ? verticalOffset : 0;
        _pending = new NavigationSnapshot(current, entries.ToArray(), offset);
    }

    /// <summary>Returns the pending snapshot once and clears it.</summary>
    public NavigationSnapshot? Take()
    {
        var snapshot = _pending;
        _pending = null;
        return snapshot;
    }

    public void Clear() => _pending = null;
}
