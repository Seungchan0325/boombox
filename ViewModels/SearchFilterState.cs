using Boombox.Core.Models;

namespace Boombox.ViewModels;

/// <summary>Resolved initial filter/source state and auto-play flag when opening a search entry.</summary>
public readonly record struct SearchOpenPlan(SearchFilterState State, bool AutoPlayFirst);

/// <summary>
/// Per-entry search filter and source tab state kept on <see cref="SearchNavigationRequest"/> so
/// Back, Forward and Stage 2 tray snapshots rebuild the search page with the active chip,
/// result source ("YT Music" / "보관함"), and any server or shelf-added chips.
/// </summary>
public sealed record SearchFilterState(
    string? FilterParams = null,
    string? SourceParams = null,
    IReadOnlyList<MoodChip>? FilterChips = null,
    bool HasServerChips = false,
    IReadOnlyList<SearchSourceTab>? SourceTabs = null)
{
    public static SearchFilterState Empty { get; } = new();

    public bool IsLibrarySource => SourceParams is not null;

    /// <summary>
    /// The filter to search with. On the library source only a shelf's "모두 보기" sets one (its
    /// params are scoped to the library); it is kept so Back reopens that shelf too.
    /// </summary>
    public string? EffectiveFilterParams => FilterParams;

    /// <summary>Params passed to <c>IInnerTubeClient.SearchAsync</c> for this state.</summary>
    public string? EffectiveSearchParams => EffectiveFilterParams ?? SourceParams;

    public static SearchFilterState Create(
        string? filterParams,
        string? sourceParams,
        IReadOnlyList<MoodChip>? filterChips = null,
        bool hasServerChips = false,
        IReadOnlyList<SearchSourceTab>? sourceTabs = null)
    {
        var normalizedSource = string.IsNullOrWhiteSpace(sourceParams) ? null : sourceParams;
        var normalizedFilter = string.IsNullOrWhiteSpace(filterParams) ? null : filterParams;

        MoodChip[]? normalizedChips = null;
        if (filterChips is { Count: > 0 })
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var valid = new List<MoodChip>(filterChips.Count);
            foreach (var chip in filterChips)
            {
                if (!string.IsNullOrWhiteSpace(chip.Params) && seen.Add(chip.Params))
                {
                    valid.Add(chip);
                }
            }

            if (valid.Count > 0)
            {
                normalizedChips = valid.ToArray();
            }
        }

        var normalizedTabs = sourceTabs is { Count: > 1 }
            ? sourceTabs.ToArray()
            : null;

        return new SearchFilterState(
            normalizedFilter,
            normalizedSource,
            normalizedChips,
            hasServerChips && normalizedChips is not null,
            normalizedTabs);
    }

    public static SearchOpenPlan ResolveOpen(
        SearchNavigationRequest request,
        bool allowAutoPlay,
        string autoPlayFilterParams)
    {
        var autoPlayFirst = request.AutoPlayFirst && allowAutoPlay;
        if (autoPlayFirst)
        {
            return new SearchOpenPlan(
                Create(
                    filterParams: autoPlayFilterParams,
                    sourceParams: null,
                    filterChips: request.State?.FilterChips,
                    hasServerChips: request.State?.HasServerChips ?? false,
                    sourceTabs: request.State?.SourceTabs),
                AutoPlayFirst: true);
        }

        return new SearchOpenPlan(request.State ?? Empty, AutoPlayFirst: false);
    }

    public static IReadOnlyList<MoodChip> BuildFilterChips(
        string allFilterLabel,
        IReadOnlyList<(string Label, string Params)> fallbackFilters,
        IReadOnlyList<MoodChip>? providedChips,
        string? selectedFilterParams,
        out bool usedProvidedChips)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var validProvided = new List<(string Label, string Params)>();
        if (providedChips is not null)
        {
            foreach (var chip in providedChips)
            {
                if (!string.IsNullOrWhiteSpace(chip.Params) &&
                    !string.Equals(chip.Label, allFilterLabel, StringComparison.Ordinal) &&
                    seen.Add(chip.Params))
                {
                    validProvided.Add((chip.Label, chip.Params));
                }
            }
        }

        usedProvidedChips = validProvided.Count > 0;
        var source = usedProvidedChips ? (IReadOnlyList<(string Label, string Params)>)validProvided : fallbackFilters;

        var result = new List<MoodChip>(source.Count + 1)
        {
            new(allFilterLabel, null, IsSelected: selectedFilterParams is null)
        };

        foreach (var (label, filterParams) in source)
        {
            result.Add(new MoodChip(
                label,
                filterParams,
                IsSelected: string.Equals(filterParams, selectedFilterParams, StringComparison.Ordinal)));
        }

        return result;
    }

    public static IReadOnlyList<SearchSourceTab>? ResolveSourceTabs(
        IReadOnlyList<SearchSourceTab> incomingTabs,
        IReadOnlyList<SearchSourceTab> currentTabs,
        string? selectedSourceParams)
    {
        // Keep the tabs once known; only the catalog response lists them with fresh params.
        if (incomingTabs.Count < 2 || (currentTabs.Count > 1 && selectedSourceParams is not null))
        {
            return null;
        }

        var result = new List<SearchSourceTab>(incomingTabs.Count);
        for (var i = 0; i < incomingTabs.Count; i++)
        {
            // The first tab is the catalog: searched without source params.
            var tabParams = i == 0
                ? null
                : incomingTabs[i].Params ?? (incomingTabs[i].IsSelected ? selectedSourceParams : null);
            if (i > 0 && string.IsNullOrWhiteSpace(tabParams))
            {
                continue;
            }

            result.Add(new SearchSourceTab(
                incomingTabs[i].Title,
                tabParams,
                IsSelected: string.Equals(tabParams, selectedSourceParams, StringComparison.Ordinal)));
        }

        return result.Count > 1 ? result : null;
    }
}
