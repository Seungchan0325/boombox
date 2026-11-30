using System.Text.Json.Serialization;
using Boombox.Core.Models;

namespace Boombox.Storage;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(Track))]
[JsonSerializable(typeof(Track[]))]
[JsonSerializable(typeof(List<Track>))]
[JsonSerializable(typeof(ArtistRef[]))]
[JsonSerializable(typeof(List<RecentCollectionEntry>))]
internal sealed partial class StorageJsonContext : JsonSerializerContext;

public static class AppDataPaths
{
    public static string GetLocalFolderPath()
    {
#if WINDOWS10_0_19041_0_OR_GREATER
        try
        {
            return Windows.Storage.ApplicationData.Current.LocalFolder.Path;
        }
        catch
        {
            // Fallback for unpackaged execution.
        }
#endif
        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "boombox");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    /// <summary>
    /// LocalCacheFolder when packaged; %LOCALAPPDATA%\boombox\cache otherwise (never the shared
    /// %TEMP%, which other users' tools clean and scan).
    /// </summary>
    public static string GetLocalCacheFolderPath()
    {
#if WINDOWS10_0_19041_0_OR_GREATER
        try
        {
            return Windows.Storage.ApplicationData.Current.LocalCacheFolder.Path;
        }
        catch
        {
            // Fallback for unpackaged execution.
        }
#endif
        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "boombox",
            "cache");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    public static string GetDatabasePath()
    {
        var dataDir = Path.Combine(GetLocalFolderPath(), "data");
        Directory.CreateDirectory(dataDir);
        return Path.Combine(dataDir, "boombox.db");
    }

    public static string GetSettingsFilePath()
        => Path.Combine(GetLocalFolderPath(), "settings.json");
}
