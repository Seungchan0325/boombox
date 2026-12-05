using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Boombox.Tests;

/// <summary>
/// Source guards for the leak / crash fixes from laptop QA round 2. These are UI-thread or WinRT
/// details that can't run in a unit test, so the tests keep the patterns from coming back.
/// </summary>
public sealed partial class LeaksRobustnessTests
{
    private static readonly string Root = FindRoot();

    /// <summary>
    /// UI-7 / CR-14: FrameworkElement.XamlRoot is already null in Unloaded, so a handler added through
    /// the property can't be removed through it and the window's XamlRoot keeps the element alive
    /// (every closed Now Playing view leaked ~1.3 MB). Subscribe through a field kept for Unloaded.
    /// </summary>
    [Fact]
    public void NoXamlRootChangedHandlerThroughTheProperty()
        => Assert.Empty(SourceFilesMatching(BareXamlRootChangedRegex()));

    [Theory]
    [InlineData("XamlRoot.Changed += OnXamlRootChanged;")]
    [InlineData("        XamlRoot.Changed -= OnXamlRootChanged;")]
    public void XamlRootGuardFlagsThePropertyForm(string code)
        => Assert.Matches(BareXamlRootChangedRegex(), code);

    [Theory]
    [InlineData("_xamlRoot.Changed += OnXamlRootChanged;")]
    [InlineData("xamlRoot.Changed -= OnXamlRootChanged;")]
    public void XamlRootGuardAllowsAKeptReference(string code)
        => Assert.DoesNotMatch(BareXamlRootChangedRegex(), code);

    /// <summary>
    /// CR-CRASH-2: Clipboard.SetContent / Flush throw when another app holds the clipboard; only
    /// LinkClipboard (which catches it and reports the failure) may call them.
    /// </summary>
    [Fact]
    public void ClipboardIsOnlyWrittenThroughLinkClipboard()
    {
        var files = SourceFilesMatching(ClipboardWriteRegex());
        Assert.Equal([Path.Combine("Views", "Helpers", "LinkClipboard.cs")], files);

        var source = File.ReadAllText(Path.Combine(Root, "Views", "Helpers", "LinkClipboard.cs"));
        Assert.Contains("catch (Exception", source);
    }

    /// <summary>CR-CRASH-2: ThemeSettings.Changed is raised off the UI thread; a lambda can't be removed either.</summary>
    [Fact]
    public void ThemeSettingsChangedIsNotHandledByAnInlineLambda()
        => Assert.Empty(SourceFilesMatching(ThemeSettingsLambdaRegex()));

    private static List<string> SourceFilesMatching(Regex regex)
    {
        string[] skipped = ["bin", "obj", "tests"];
        return Directory.EnumerateDirectories(Root)
            .Where(d => !skipped.Contains(Path.GetFileName(d)) && !Path.GetFileName(d).StartsWith('.'))
            .SelectMany(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(Root, "*.cs"))
            .Where(file => regex.IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(Root, file))
            .ToList();
    }

    private static string FindRoot([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));

    // "XamlRoot.Changed +=/-=" not preceded by a member access or identifier character (so the
    // element's own XamlRoot property, not a kept field/local like _xamlRoot or xamlRoot).
    [GeneratedRegex(@"(?<![\w.])XamlRoot\.Changed\s*[-+]=")]
    private static partial Regex BareXamlRootChangedRegex();

    [GeneratedRegex(@"\bClipboard\.(?:SetContent|Flush)\s*\(")]
    private static partial Regex ClipboardWriteRegex();

    [GeneratedRegex(@"[Tt]hemeSettings\.Changed\s*\+=\s*\(")]
    private static partial Regex ThemeSettingsLambdaRegex();
}
