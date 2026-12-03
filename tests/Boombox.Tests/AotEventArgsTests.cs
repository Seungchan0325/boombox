using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Boombox.Tests;

/// <summary>
/// Guards against casts that only fail in the NativeAOT build. CompositionTarget.Rendering passes
/// its args as <c>object</c>; under NativeAOT they arrive as a plain IInspectable, a cast to
/// RenderingEventArgs throws InvalidCastException, and an exception in a XAML event handler ends
/// the process (0xc000027b). That's how showing synced lyrics crashed the Release build.
/// </summary>
public sealed partial class AotEventArgsTests
{
    private static readonly string Root = FindRoot();

    [Fact]
    public void NoSourceReadsRenderingEventArgs()
    {
        string[] skipped = ["bin", "obj", "tests"];
        var offenders = Directory.EnumerateDirectories(Root)
            .Where(d => !skipped.Contains(Path.GetFileName(d)) && !Path.GetFileName(d).StartsWith('.'))
            .SelectMany(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(Root, "*.cs"))
            .Where(file => RenderingEventArgsUseRegex().IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(Root, file))
            .ToList();

        Assert.Empty(offenders);
    }

    private static string FindRoot([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));

    // A cast, "as" or "is" pattern on the type; the explanatory comment in SyncedLyricsControl names
    // it without any of those.
    [GeneratedRegex(@"\(\s*RenderingEventArgs\s*\)|\b(?:as|is)\s+RenderingEventArgs\b")]
    private static partial Regex RenderingEventArgsUseRegex();
}
