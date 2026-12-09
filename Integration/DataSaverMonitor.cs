using Boombox.Core;
using Boombox.Core.Models;
using Boombox.Playback;
using Boombox.Storage;
using Windows.Networking.Connectivity;

namespace Boombox.Integration;

/// <summary>
/// Decides whether data saver is on (the setting plus whether Windows reports the connection as metered)
/// and applies it: the engine streams at the effective quality, and offline auto-sync is skipped while it
/// is on (<see cref="OfflineSyncService"/> asks <see cref="IsActive"/>). Lives for the whole process.
/// </summary>
public sealed class DataSaverMonitor
{
    private readonly SettingsStore _settings;
    private readonly AudioPlaybackEngine _engine;
    private readonly OfflineSyncService _offlineSync;
    private readonly object _gate = new();
    private bool _isMetered;
    private bool _isActive;

    public DataSaverMonitor(SettingsStore settings, AudioPlaybackEngine engine, OfflineSyncService offlineSync)
    {
        _settings = settings;
        _engine = engine;
        _offlineSync = offlineSync;
        _offlineSync.IsDataSaverActive = () => IsActive;
        _isMetered = ReadIsMetered();
        _settings.SettingsChanged += (_, _) => Update();
        NetworkInformation.NetworkStatusChanged += OnNetworkStatusChanged;
        Update();
    }

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _isActive;
            }
        }
    }

    /// <summary>Raised on any thread when <see cref="IsActive"/> changes.</summary>
    public event EventHandler<bool>? ActiveChanged;

    private void OnNetworkStatusChanged(object? sender)
    {
        lock (_gate)
        {
            _isMetered = ReadIsMetered();
        }

        Update();
    }

    private void Update()
    {
        var settings = _settings.Current;
        bool active, changed;
        lock (_gate)
        {
            active = DataSaverPolicy.IsActive(settings.DataSaver, _isMetered);
            changed = active != _isActive;
            _isActive = active;
            _engine.StreamingQuality = DataSaverPolicy.EffectiveStreamingQuality(settings.StreamingQuality, active);
        }

        if (!changed)
        {
            return;
        }

        DiagLog.Write("DataSaver", active ? "on" : "off");
        if (!active)
        {
            _offlineSync.ResumeAutoSync(); // Catch up on the syncs skipped while it was on.
        }

        ActiveChanged?.Invoke(this, active);
    }

    private static bool ReadIsMetered()
    {
        try
        {
            if (NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost() is not { } cost)
            {
                return false; // Offline: nothing to save.
            }

            return DataSaverPolicy.IsMetered(
                isUnrestricted: cost.NetworkCostType is NetworkCostType.Unrestricted or NetworkCostType.Unknown,
                isRoaming: cost.Roaming,
                isOverDataLimit: cost.OverDataLimit,
                isApproachingDataLimit: cost.ApproachingDataLimit);
        }
        catch (Exception ex)
        {
            DiagLog.Write("DataSaver", $"Connection cost unavailable: {ex.Message}");
            return false;
        }
    }
}
