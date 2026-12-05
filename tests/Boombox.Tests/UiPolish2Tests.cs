using System.Runtime.CompilerServices;
using Boombox.Core.Models;
using Boombox.ViewModels;
using Xunit;

namespace Boombox.Tests;

/// <summary>Laptop QA round 2 UI fixes.</summary>
public sealed class UiPolish2Tests
{
    private static readonly string Root = FindRoot();

    private static readonly PlaylistSummary[] Library =
    [
        new("PLsaved123", "Saved"),
        new("RDCLAK5uy_top100", "한국 인기곡 Top100"),
        new("PLmine", "Mine", IsOwned: true),
    ];

    // Card menus show "보관함에 저장" or "보관함에서 삭제", not both, when the state is known.
    [Theory]
    [InlineData("VLPLsaved123", null, true)]
    [InlineData(null, "PLsaved123", true)]
    [InlineData("VLRDCLAK5uy_top100", "RDCLAK5uy_top100", true)]
    [InlineData("VLPLother", null, false)]
    [InlineData(null, "PLother", false)]
    public void PlaylistCardLibraryStateComesFromTheLibraryList(string? browseId, string? playlistId, bool expected)
    {
        var card = new BrowseItem(BrowseItemKind.Playlist, "x", BrowseId: browseId, PlaylistId: playlistId);
        Assert.Equal(expected, LibraryMembership.IsInLibrary(card, Library, libraryLoaded: true));
    }

    [Fact]
    public void LibraryStateIsUnknownBeforeTheListLoads()
    {
        var card = new BrowseItem(BrowseItemKind.Playlist, "x", BrowseId: "VLPLother");
        Assert.Null(LibraryMembership.IsInLibrary(card, [], libraryLoaded: false));
    }

    [Fact]
    public void AlbumLibraryStateIsUnknown()
    {
        // Albums aren't in the library playlist list; an album with a playlist id must not read as "not saved".
        var album = new BrowseItem(BrowseItemKind.Album, "x", BrowseId: "MPREb_abc", PlaylistId: "OLAK5uy_abc");
        Assert.Null(LibraryMembership.IsInLibrary(album, Library, libraryLoaded: true));
    }

    // UI-3: Alt+Right and the Forward key go forward, like the mouse forward button.
    [Fact]
    public void ShellHasForwardKeyboardAccelerators()
    {
        var source = File.ReadAllText(Path.Combine(Root, "Views", "ShellView.xaml.cs"));
        Assert.Contains("Key = VirtualKey.GoForward", source);
        // Alt+arrows in PreviewKeyDown: an accelerator would lose them to a focused list / chip / slider.
        Assert.Contains("PreviewKeyDown += OnPreviewNavigationKeyDown", source);
        Assert.Contains("e.Key == VirtualKey.Left ? TryGoBack() : TryGoForward()", source);
    }

    // UI-6 / CR-4: both seek sliders seek on a UI Automation value set.
    [Theory]
    [InlineData("Controls", "PlayerBarControl.xaml.cs")]
    [InlineData("Views", "NowPlayingView.xaml.cs")]
    public void SeekSlidersHandleExternalValueSets(string folder, string file)
    {
        var source = File.ReadAllText(Path.Combine(Root, folder, file));
        Assert.Contains("ExternalSeekDetector(SeekSlider,", source);
        Assert.Contains("_externalSeek?.OnValueChanged(e.NewValue)", source);
    }

    // UI-4 / CR-7: the correction link runs a normal search (title bar box + navigation entry).
    [Fact]
    public void CorrectionLinkSubmitsThroughTheShell()
    {
        var source = File.ReadAllText(Path.Combine(Root, "ViewModels", "SearchViewModel.cs"));
        var start = source.IndexOf("private Task ApplyCorrectionAsync()", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var body = source[start..source.IndexOf("[RelayCommand]", start, StringComparison.Ordinal)];
        Assert.Contains("_shell.SubmitSearch(target)", body);
        Assert.DoesNotContain("SearchAsync(", body);
    }

    // UI-2: a submitted search drops suggestions still being fetched.
    [Fact]
    public void SubmittingASearchCancelsPendingSuggestions()
    {
        var source = File.ReadAllText(Path.Combine(Root, "ViewModels", "ShellViewModel.cs"));
        var start = source.IndexOf("public void SubmitSearch(", StringComparison.Ordinal);
        var body = source[start..source.IndexOf("NavigationRequested?.Invoke", start, StringComparison.Ordinal)];
        Assert.Contains("CancelSearchSuggestions()", body);
    }

    // Queue Delete / Shift+F10: ItemFromContainer / ContainerFromItem don't round-trip our view models
    // under NativeAOT; the queue maps rows by index instead.
    [Fact]
    public void QueueRowsAreMappedByIndex()
    {
        var source = File.ReadAllText(Path.Combine(Root, "Views", "ShellView.xaml.cs"));
        Assert.DoesNotContain("QueueListView.ItemFromContainer(", source);
        Assert.DoesNotContain("QueueListView.ContainerFromItem(", source);
        Assert.Contains("QueueListView.IndexFromContainer(container)", source);
    }

    // Under NativeAOT a ListViewItem from the visual tree is projected as ContentControl: containers
    // must be recognised by their list, never by a type test.
    [Fact]
    public void NoListViewItemTypeTests()
    {
        string[] skipped = ["bin", "obj", "tests"];
        var offenders = Directory.EnumerateDirectories(Root)
            .Where(d => !skipped.Contains(Path.GetFileName(d)) && !Path.GetFileName(d).StartsWith('.'))
            .SelectMany(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories))
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(
                File.ReadAllText(f), @"\b(?:is|as)\s+(?:not\s+)?ListViewItem\b|\bnot\s+ListViewItem\b"))
            .Select(f => Path.GetRelativePath(Root, f))
            .ToList();
        Assert.Empty(offenders);
    }

    private static string FindRoot([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));
}
