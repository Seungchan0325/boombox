using System.Text.Json;
using Boombox.Core.Models;

namespace Boombox.Storage;

/// <summary>
/// Persists user preferences to LocalFolder\settings.json using AOT-safe System.Text.Json.
/// </summary>
public sealed class SettingsStore
{
    private readonly string _settingsPath;
    private readonly Lock _gate = new();
    private AppSettings _current;

    public SettingsStore(string? settingsPath = null)
    {
        _settingsPath = string.IsNullOrWhiteSpace(settingsPath)
            ? AppDataPaths.GetSettingsFilePath()
            : settingsPath;

        _current = LoadInternal();
    }

    public AppSettings Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public event EventHandler<AppSettings>? SettingsChanged;

    public AppSettings Update(Func<AppSettings, AppSettings> mutator)
    {
        AppSettings updated;
        lock (_gate)
        {
            updated = mutator(_current);
            if (updated == _current)
            {
                return updated;
            }

            _current = updated;
            SaveInternal(updated);
        }

        SettingsChanged?.Invoke(this, updated);
        return updated;
    }

    private AppSettings LoadInternal()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var parsed = JsonSerializer.Deserialize(json, StorageJsonContext.Default.AppSettings);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }
        catch
        {
            // Fall back to defaults if file is corrupt.
        }

        return new AppSettings();
    }

    private void SaveInternal(AppSettings settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = _settingsPath + ".tmp";
            var json = JsonSerializer.Serialize(settings, StorageJsonContext.Default.AppSettings);
            File.WriteAllText(tmp, json);
            File.Move(tmp, _settingsPath, overwrite: true);
        }
        catch
        {
            // Keep app running even if settings write fails.
        }
    }
}
