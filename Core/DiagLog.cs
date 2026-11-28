using Windows.Storage;

namespace Boombox.Core;

internal static class DiagLog
{
    private static readonly Lock Gate = new();
    private static string? _logPath;

    public static void Reset()
    {
        lock (Gate)
        {
            _logPath = Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "diag.log");
            try { File.WriteAllText(_logPath, $"=== boombox diag {DateTimeOffset.Now:O} ==={Environment.NewLine}"); } catch { }
        }
    }

    public static void Write(string category, string message)
    {
        lock (Gate)
        {
            _logPath ??= Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "diag.log");
            try
            {
                File.AppendAllText(_logPath, $"{DateTimeOffset.Now:HH:mm:ss.fff} [{category}] {message}{Environment.NewLine}");
            }
            catch
            {
                // Ignore diagnostic IO errors.
            }
        }
    }
}
