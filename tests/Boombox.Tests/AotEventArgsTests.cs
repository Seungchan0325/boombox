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
        => Assert.Empty(SourceFilesMatching(RenderingEventArgsUseRegex()));

    /// <summary>
    /// <c>AppActivationArguments.Data</c> is <c>object</c> too: under NativeAOT a toast or launch
    /// activation's args can arrive as a plain IInspectable, so an is/as/cast to the sealed runtime
    /// class is false (or throws) and the toast click is dropped. Integration/ActivationData projects
    /// them with FromAbi instead.
    /// </summary>
    [Fact]
    public void NoSourceCastsActivationDataToARuntimeClass()
        => Assert.Empty(SourceFilesMatching(ActivationDataRuntimeClassCastRegex()));

    [Theory]
    [InlineData("activation.Data is Microsoft.Windows.AppNotifications.AppNotificationActivatedEventArgs toastArgs")]
    [InlineData("e.Data as AppNotificationActivatedEventArgs")]
    [InlineData("args.Data is LaunchActivatedEventArgs launch")]
    [InlineData("(Windows.ApplicationModel.Activation.LaunchActivatedEventArgs)activation.Data")]
    public void ActivationDataGuardFlagsRuntimeClassCasts(string code)
        => Assert.Matches(ActivationDataRuntimeClassCastRegex(), code);

    [Theory]
    [InlineData("activation.Data as Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs")]
    [InlineData("ActivationData.AsNotificationArgs(activation.Data) is { } toastArgs")]
    [InlineData("data is AppNotificationActivatedEventArgs args")]
    public void ActivationDataGuardAllowsInterfacesAndTheHelper(string code)
        => Assert.DoesNotMatch(ActivationDataRuntimeClassCastRegex(), code);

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

    // A cast, "as" or "is" pattern on the type; the explanatory comment in SyncedLyricsControl names
    // it without any of those.
    [GeneratedRegex(@"\(\s*RenderingEventArgs\s*\)|\b(?:as|is)\s+RenderingEventArgs\b")]
    private static partial Regex RenderingEventArgsUseRegex();

    // "x.Data is/as T" or "(T)x.Data" where T is an *ActivatedEventArgs runtime class (a name not
    // starting with I + capital, i.e. not an interface, which IInspectable can still cast to).
    [GeneratedRegex(@"\.Data\s+(?:is|as)\s+(?:\w+\.)*(?!I[A-Z])\w*ActivatedEventArgs\b|\(\s*(?:\w+\.)*(?!I[A-Z])\w*ActivatedEventArgs\s*\)\s*[\w.]*\.Data\b")]
    private static partial Regex ActivationDataRuntimeClassCastRegex();
}
