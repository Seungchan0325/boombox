using Boombox.Core.Models;
using Boombox.ViewModels;
using Xunit;

namespace Boombox.Tests;

public sealed class SearchFilterRestoreTests
{
    private const string SongsFallbackParams = "EgWKAQIIAWoMEAMQBBAJEAoQBRAV";
    private const string AlbumsFallbackParams = "EgWKAQIYAWoMEAMQBBAJEAoQBRAV";
    private const string LibrarySourceParams = "agIYAg%3D%3D";

    private static readonly (string Label, string Params)[] FallbackFilters =
    [
        ("노래", SongsFallbackParams),
        ("동영상", "EgWKAQIQAWoMEAMQBBAJEAoQBRAV"),
        ("앨범", AlbumsFallbackParams),
    ];

    private static readonly SearchSourceTab[] DefaultSourceTabs =
    [
        new("YT Music", "agIYAQ%3D%3D", IsSelected: true),
        new("보관함", LibrarySourceParams, IsSelected: false),
    ];

    [Fact]
    public void BrandNewSearchRequest_StartsAtAllOnCatalog_WithoutAffectingOlderEntries()
    {
        var olderRequest = new SearchNavigationRequest("IU")
        {
            State = SearchFilterState.Create(
                filterParams: SongsFallbackParams,
                sourceParams: null,
                filterChips: [new MoodChip("노래", SongsFallbackParams, IsSelected: true)],
                hasServerChips: true,
                sourceTabs: DefaultSourceTabs)
        };
        var freshRequest = new SearchNavigationRequest("NewJeans");

        var plan = SearchFilterState.ResolveOpen(freshRequest, allowAutoPlay: true, SongsFallbackParams);

        Assert.False(plan.AutoPlayFirst);
        Assert.Null(plan.State.EffectiveFilterParams);
        Assert.Null(plan.State.SourceParams);
        Assert.False(plan.State.IsLibrarySource);
        Assert.Null(plan.State.EffectiveSearchParams);
        Assert.Equal(SongsFallbackParams, olderRequest.State!.EffectiveFilterParams);
    }

    [Theory]
    [InlineData(SongsFallbackParams, false, "노래")]
    [InlineData("SERVER_SONGS_TOKEN", true, "노래")]
    [InlineData("SHELF_MORE_PODCASTS", true, "팟캐스트")]
    public void BackOrForward_RestoresCatalogFilterServerChipsAndShelfChips(
        string selectedParams,
        bool hasServerChips,
        string expectedLabel)
    {
        var savedChips = new[]
        {
            new MoodChip("노래", hasServerChips ? "SERVER_SONGS_TOKEN" : SongsFallbackParams),
            new MoodChip("앨범", AlbumsFallbackParams),
            new MoodChip("팟캐스트", "SHELF_MORE_PODCASTS"),
        };
        var request = new SearchNavigationRequest("aespa")
        {
            State = SearchFilterState.Create(
                filterParams: selectedParams,
                sourceParams: null,
                filterChips: savedChips,
                hasServerChips: hasServerChips,
                sourceTabs: DefaultSourceTabs)
        };

        var plan = SearchFilterState.ResolveOpen(request, allowAutoPlay: false, SongsFallbackParams);

        Assert.False(plan.AutoPlayFirst);
        Assert.Equal(selectedParams, plan.State.EffectiveFilterParams);
        Assert.Equal(selectedParams, plan.State.EffectiveSearchParams);
        Assert.False(plan.State.IsLibrarySource);
        Assert.Equal(hasServerChips, plan.State.HasServerChips);

        var rebuilt = SearchFilterState.BuildFilterChips(
            "전체",
            FallbackFilters,
            plan.State.FilterChips,
            plan.State.EffectiveFilterParams,
            out var usedProvided);
        Assert.True(usedProvided);
        Assert.Equal("전체", rebuilt[0].Label);
        Assert.False(rebuilt[0].IsSelected);

        var active = Assert.Single(rebuilt, static c => c.IsSelected);
        Assert.Equal(expectedLabel, active.Label);
        Assert.Equal(selectedParams, active.Params);
    }

    [Fact]
    public void BackOrForward_RestoresLibrarySourceTabsAndPreservedCatalogChips()
    {
        var serverChips = new[]
        {
            new MoodChip("노래", "SERVER_SONGS"),
            new MoodChip("아티스트", "SERVER_ARTISTS"),
        };
        var libraryTabs = new[]
        {
            new SearchSourceTab("YT Music", null, IsSelected: false),
            new SearchSourceTab("보관함", LibrarySourceParams, IsSelected: true),
        };
        var request = new SearchNavigationRequest("coldplay")
        {
            State = SearchFilterState.Create(
                filterParams: null,
                sourceParams: LibrarySourceParams,
                filterChips: serverChips,
                hasServerChips: true,
                sourceTabs: libraryTabs)
        };

        var plan = SearchFilterState.ResolveOpen(request, allowAutoPlay: false, SongsFallbackParams);

        Assert.False(plan.AutoPlayFirst);
        Assert.True(plan.State.IsLibrarySource);
        Assert.Null(plan.State.EffectiveFilterParams);
        Assert.Equal(LibrarySourceParams, plan.State.SourceParams);
        Assert.Equal(LibrarySourceParams, plan.State.EffectiveSearchParams);
        Assert.True(plan.State.HasServerChips);
        Assert.Equal(2, plan.State.FilterChips!.Count);

        var resolvedTabs = SearchFilterState.ResolveSourceTabs(plan.State.SourceTabs!, [], plan.State.SourceParams);
        Assert.NotNull(resolvedTabs);
        Assert.Equal(2, resolvedTabs.Count);
        Assert.False(resolvedTabs[0].IsSelected);
        Assert.Null(resolvedTabs[0].Params);
        Assert.True(resolvedTabs[1].IsSelected);
        Assert.Equal(LibrarySourceParams, resolvedTabs[1].Params);
    }

    [Fact]
    public void Create_NormalizesBlankParamsLibraryFilterAndEmptyChipCloud()
    {
        var blankState = SearchFilterState.Create(
            filterParams: "   ",
            sourceParams: " ",
            filterChips: [new MoodChip("전체", null), new MoodChip("Blank", "  ")],
            hasServerChips: true,
            sourceTabs: [new SearchSourceTab("YT Music", null, true)]);

        Assert.Null(blankState.FilterParams);
        Assert.Null(blankState.SourceParams);
        Assert.False(blankState.IsLibrarySource);
        Assert.Null(blankState.FilterChips);
        Assert.False(blankState.HasServerChips);
        Assert.Null(blankState.SourceTabs);

        // A shelf's "모두 보기" on the library source: the filter is kept (review finding on #59).
        var libraryWithFilter = SearchFilterState.Create("LIBRARY_SHELF", LibrarySourceParams);
        Assert.Equal("LIBRARY_SHELF", libraryWithFilter.FilterParams);
        Assert.Equal("LIBRARY_SHELF", libraryWithFilter.EffectiveFilterParams);
        Assert.Equal("LIBRARY_SHELF", libraryWithFilter.EffectiveSearchParams);
        Assert.True(libraryWithFilter.IsLibrarySource);
    }

    [Fact]
    public void ResolveOpen_OnBack_RestoresALibraryShelfFilter()
    {
        // 보관함 source + a shelf's "모두 보기": Back used to reopen the library's unified results.
        var request = new SearchNavigationRequest("coldplay")
        {
            State = SearchFilterState.Create(
                filterParams: "LIBRARY_SONGS",
                sourceParams: LibrarySourceParams,
                filterChips: [new MoodChip("노래", SongsFallbackParams), new MoodChip("보관함의 노래", "LIBRARY_SONGS", true)])
        };

        var plan = SearchFilterState.ResolveOpen(request, allowAutoPlay: false, SongsFallbackParams);

        Assert.True(plan.State.IsLibrarySource);
        Assert.Equal("LIBRARY_SONGS", plan.State.EffectiveFilterParams);
        var chips = SearchFilterState.BuildFilterChips("전체", [("노래", SongsFallbackParams)], plan.State.FilterChips, plan.State.EffectiveFilterParams, out _);
        Assert.Contains(chips, c => c.Params == "LIBRARY_SONGS" && c.IsSelected && c.Label == "보관함의 노래");
    }

    [Fact]
    public void BuildFilterChips_StartsWithAll_DeduplicatesAndFallsBackWhenEmpty()
    {
        var provided = new[]
        {
            new MoodChip("전체", "IGNORED_ALL_PARAMS"),
            new MoodChip("Blank", "  "),
            new MoodChip("노래", "S1"),
            new MoodChip("노래 중복", "S1"),
            new MoodChip("앨범", "A1"),
        };

        var built = SearchFilterState.BuildFilterChips("전체", FallbackFilters, provided, "A1", out var usedProvided);

        Assert.True(usedProvided);
        Assert.Equal(["전체", "노래", "앨범"], built.Select(static c => c.Label));
        Assert.Equal([false, false, true], built.Select(static c => c.IsSelected));

        var fallbackBuilt = SearchFilterState.BuildFilterChips(
            "전체",
            FallbackFilters,
            [new MoodChip("전체", "X"), new MoodChip("Empty", null)],
            selectedFilterParams: null,
            out var usedFallbackProvided);

        Assert.False(usedFallbackProvided);
        Assert.Equal(["전체", "노래", "동영상", "앨범"], fallbackBuilt.Select(static c => c.Label));
        Assert.True(fallbackBuilt[0].IsSelected);
    }

    [Fact]
    public void ResolveSourceTabs_HandlesLibraryPreservationMissingParamsAndCatalogRefresh()
    {
        var currentLibraryTabs = new[]
        {
            new SearchSourceTab("YT Music", null, IsSelected: false),
            new SearchSourceTab("보관함", LibrarySourceParams, IsSelected: true),
        };

        // Already on library with known tabs: keep them even when server sends another set.
        Assert.Null(SearchFilterState.ResolveSourceTabs(DefaultSourceTabs, currentLibraryTabs, LibrarySourceParams));

        // Filtered catalog response missing params on the second tab: keep existing tabs instead of dropping them.
        var brokenTabs = new[]
        {
            new SearchSourceTab("YT Music", null, IsSelected: true),
            new SearchSourceTab("보관함", null, IsSelected: false),
        };
        Assert.Null(SearchFilterState.ResolveSourceTabs(brokenTabs, DefaultSourceTabs, selectedSourceParams: null));

        // Library response where the selected library tab omits its own params: fills selectedSourceParams.
        var omittedLibraryParams = new[]
        {
            new SearchSourceTab("YT Music", "agIYAQ%3D%3D", IsSelected: false),
            new SearchSourceTab("보관함", null, IsSelected: true),
        };
        var recovered = SearchFilterState.ResolveSourceTabs(omittedLibraryParams, [], LibrarySourceParams);
        Assert.NotNull(recovered);
        Assert.Null(recovered[0].Params);
        Assert.False(recovered[0].IsSelected);
        Assert.Equal(LibrarySourceParams, recovered[1].Params);
        Assert.True(recovered[1].IsSelected);

        // Switching back to catalog refreshes tabs and selects YT Music.
        var backToCatalog = SearchFilterState.ResolveSourceTabs(DefaultSourceTabs, currentLibraryTabs, selectedSourceParams: null);
        Assert.NotNull(backToCatalog);
        Assert.True(backToCatalog[0].IsSelected);
        Assert.False(backToCatalog[1].IsSelected);
    }

    [Fact]
    public void AutoPlayFirst_RunsOnlyOnNewNavigation_AndNeverOnBackOrForward()
    {
        var request = new SearchNavigationRequest("Yellow", AutoPlayFirst: true);

        var newPlan = SearchFilterState.ResolveOpen(request, allowAutoPlay: true, SongsFallbackParams);
        Assert.True(newPlan.AutoPlayFirst);
        Assert.Equal(SongsFallbackParams, newPlan.State.EffectiveFilterParams);
        Assert.False(newPlan.State.IsLibrarySource);

        // Simulate user having saved Songs (or another filter) before navigating away and pressing Back.
        request.State = SearchFilterState.Create(AlbumsFallbackParams, sourceParams: null, sourceTabs: DefaultSourceTabs);

        var backPlan = SearchFilterState.ResolveOpen(request, allowAutoPlay: false, SongsFallbackParams);
        Assert.False(backPlan.AutoPlayFirst);
        Assert.Equal(AlbumsFallbackParams, backPlan.State.EffectiveFilterParams);
    }

    [Fact]
    public void Stage2TraySnapshot_PreservesFilterAndSourceState_WithoutReplayingAutoPlay()
    {
        var currentState = SearchFilterState.Create(
            filterParams: SongsFallbackParams,
            sourceParams: null,
            filterChips: [new MoodChip("노래", SongsFallbackParams, IsSelected: true)],
            hasServerChips: true,
            sourceTabs: DefaultSourceTabs);
        var backState = SearchFilterState.Create(
            filterParams: null,
            sourceParams: LibrarySourceParams,
            sourceTabs:
            [
                new SearchSourceTab("YT Music", null, IsSelected: false),
                new SearchSourceTab("보관함", LibrarySourceParams, IsSelected: true),
            ]);

        var currentRequest = new SearchNavigationRequest("coldplay", AutoPlayFirst: true) { State = currentState };
        var backRequest = new SearchNavigationRequest("IU", AutoPlayFirst: false) { State = backState };

        var store = new NavigationStateStore();
        store.Save(
            new NavigationEntrySnapshot(typeof(int), currentRequest),
            [new NavigationEntrySnapshot(typeof(int), backRequest)],
            verticalOffset: 240);

        var snapshot = store.Take()!;
        var restoredCurrent = Assert.IsType<SearchNavigationRequest>(snapshot.Current.Parameter);
        var restoredBack = Assert.IsType<SearchNavigationRequest>(snapshot.BackStack[0].Parameter);

        Assert.False(restoredCurrent.AutoPlayFirst);
        Assert.Equal(currentState, restoredCurrent.State);
        Assert.Equal("coldplay", SearchNavigationRequest.QueryForSearchBox(restoredCurrent));

        Assert.False(restoredBack.AutoPlayFirst);
        Assert.Equal(backState, restoredBack.State);
        Assert.Equal("IU", SearchNavigationRequest.QueryForSearchBox(restoredBack));

        // Frame.Navigate on Stage 2 restore raises NavigationMode.New (allowAutoPlay: true),
        // yet AutoPlayFirst was stripped so it opens the saved filter without auto-playing.
        var reopenedCurrent = SearchFilterState.ResolveOpen(restoredCurrent, allowAutoPlay: true, SongsFallbackParams);
        Assert.False(reopenedCurrent.AutoPlayFirst);
        Assert.Equal(SongsFallbackParams, reopenedCurrent.State.EffectiveFilterParams);
        Assert.True(reopenedCurrent.State.HasServerChips);
    }
}
