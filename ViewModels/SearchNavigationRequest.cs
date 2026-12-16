namespace Boombox.ViewModels;

/// <summary>Opens the search page for <paramref name="Query"/>; <paramref name="AutoPlayFirst"/> plays the first song once.</summary>
public sealed record SearchNavigationRequest(string Query, bool AutoPlayFirst = false) : IOneShotNavigationParameter
{
    /// <summary>
    /// The filter chip and source tab state last active on this search entry. Updated as the user
    /// switches chips or sources so Back, Forward and Stage 2 tray snapshots reopen the same view.
    /// </summary>
    public SearchFilterState? State { get; set; }

    public object WithoutOneShotActions() => AutoPlayFirst ? this with { AutoPlayFirst = false } : this;

    /// <summary>
    /// The text the title bar search box should show once <paramref name="navigationParameter"/>'s
    /// page is open (also on Back / Forward, so the box matches the results); null for other pages.
    /// </summary>
    public static string? QueryForSearchBox(object? navigationParameter)
        => navigationParameter is SearchNavigationRequest { Query: var query } ? query : null;
}
