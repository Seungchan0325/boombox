using System.Diagnostics;
#if WINDOWS
using Windows.Storage;
#endif

namespace Boombox.Core;

/// <summary>
/// Timing log for playback and lyrics, written to LocalCache\perf.log. Always on in Debug; in
/// Release only when LocalState\perf-log exists, so measurements can use a Release build without
/// affecting normal use.
/// </summary>
internal static class PerfLog
{
    private static readonly Lock Gate = new();
    private static readonly Lazy<string?> s_path = new(ResolvePath);

    public static bool IsEnabled => s_path.Value is not null;

    /// <summary>A start point for <see cref="Ms"/>.</summary>
    public static long Start() => Stopwatch.GetTimestamp();

    /// <summary>Milliseconds since <paramref name="start"/>.</summary>
    public static long Ms(long start) => (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    /// <summary>Milliseconds since the process started (-1 when logging is off).</summary>
    public static long SinceProcessStart()
    {
        if (!IsEnabled)
        {
            return -1;
        }

        try
        {
            using var process = Process.GetCurrentProcess();
            return (long)(DateTime.Now - process.StartTime).TotalMilliseconds;
        }
        catch
        {
            return -1;
        }
    }

    public static void Write(string category, string message)
    {
        if (s_path.Value is not { } path)
        {
            return;
        }

        lock (Gate)
        {
            try
            {
                File.AppendAllText(path, $"{DateTimeOffset.Now:HH:mm:ss.fff} [{category}] {message}{Environment.NewLine}");
            }
            catch
            {
                // Timing must never affect the app.
            }
        }
    }

    private static string? ResolvePath()
    {
#if WINDOWS
        try
        {
#if !DEBUG
            if (!File.Exists(Path.Combine(ApplicationData.Current.LocalFolder.Path, "perf-log")))
            {
                return null;
            }
#endif
            return Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "perf.log");
        }
        catch
        {
            // No package identity (e.g. unit tests): fall through.
        }
#endif
#if DEBUG
        return Path.Combine(Path.GetTempPath(), "boombox-perf.log");
#else
        return null;
#endif
    }
}
