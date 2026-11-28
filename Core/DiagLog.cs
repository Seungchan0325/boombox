using System.Diagnostics;
#if WINDOWS
using Windows.Storage;
#endif

namespace Boombox.Core;

internal static class DiagLog
{
#if DEBUG
    private static readonly Lock Gate = new();
    private static string? _logPath;
#endif

    [Conditional("DEBUG")]
    public static void Reset()
    {
#if DEBUG
        lock (Gate)
        {
            _logPath = ResolveLogPath();
            try
            {
                File.WriteAllText(_logPath, $"=== boombox diag {DateTimeOffset.Now:O} ==={Environment.NewLine}");
            }
            catch
            {
                // Ignore diagnostic IO errors.
            }
        }
#endif
    }

    [Conditional("DEBUG")]
    public static void Write(string category, string message)
    {
#if DEBUG
        lock (Gate)
        {
            _logPath ??= ResolveLogPath();
            try
            {
                File.AppendAllText(_logPath, $"{DateTimeOffset.Now:HH:mm:ss.fff} [{category}] {message}{Environment.NewLine}");
            }
            catch
            {
                // Ignore diagnostic IO errors.
            }
        }
#endif
    }

#if DEBUG
    private static string ResolveLogPath()
    {
#if WINDOWS
        try
        {
            return Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "diag.log");
        }
        catch
        {
            // Fallback when running outside package identity (e.g. unit tests).
        }
#endif
        return Path.Combine(Path.GetTempPath(), "boombox-diag.log");
    }
#endif
}
