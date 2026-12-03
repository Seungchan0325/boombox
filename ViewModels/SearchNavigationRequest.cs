namespace Boombox.ViewModels;

/// <summary>Opens the search page for <paramref name="Query"/>; <paramref name="AutoPlayFirst"/> plays the first song once.</summary>
public sealed record SearchNavigationRequest(string Query, bool AutoPlayFirst = false) : IOneShotNavigationParameter
{
    public object WithoutOneShotActions() => AutoPlayFirst ? this with { AutoPlayFirst = false } : this;
}
