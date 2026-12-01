using Microsoft.Windows.ApplicationModel.Resources;

namespace Boombox.Core;

/// <summary>
/// Code-side string lookup from <c>Strings/&lt;lang&gt;/Resources.resw</c> (04-app-architecture.md §4.5).
/// XAML uses <c>x:Uid</c>; shell surfaces (tray menu, thumbnail toolbar, toasts, JumpList) use this.
/// Thread-agnostic, so playback-thread callers (toasts) can use it without the UI dispatcher.
/// </summary>
public static class Loc
{
    private static readonly Lazy<ResourceLoader?> s_loader = new(CreateLoader);

    public static string Get(string key)
    {
        try
        {
            var value = s_loader.Value?.GetString(key);
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }
        catch
        {
            // Missing key or no resources.pri (unpackaged run): fall through.
        }

        DiagLog.Write("Loc", $"Missing string resource '{key}'");
        return key;
    }

    public static string Format(string key, params object?[] args)
        => string.Format(System.Globalization.CultureInfo.CurrentCulture, Get(key), args);

    /// <summary>
    /// A counted phrase: <paramref name="key"/>, or <paramref name="key"/> + "One" for exactly one.
    /// {0} is the count, with "+" when more items haven't been loaded yet.
    /// </summary>
    public static string FormatCount(string key, int count, bool hasMore = false)
        => Format(count == 1 && !hasMore ? key + "One" : key, hasMore ? $"{count}+" : count.ToString());

    private static ResourceLoader? CreateLoader()
    {
        try
        {
            return new ResourceLoader();
        }
        catch
        {
            return null;
        }
    }
}
