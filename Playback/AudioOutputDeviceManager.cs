using Boombox.Core.Models;
using Boombox.Storage;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace Boombox.Playback;

public sealed record AudioOutputDevice(string Id, string Name, bool IsSystemDefault);

/// <summary>A pinned device disappeared; playback fell back to the default device.</summary>
public sealed record AudioDeviceLostInfo(string DeviceName, bool PlaybackPaused);

/// <summary>
/// Output-device list, selection and hot-plug recovery (02-native-playback.md §5.1).
/// "Follow system default" sets <c>MediaPlayer.AudioDevice = null</c> and lets Windows re-route;
/// a pinned device that disappears is debounced (300 ms), then playback pauses (setting) and falls
/// back to the default. If the same device returns within 30 s and the user did not pick another
/// one, it is pinned again. All callbacks run on WinRT thread-pool threads, never the UI thread.
/// </summary>
public sealed class AudioOutputDeviceManager : IDisposable
{
    private readonly AudioPlaybackEngine _engine;
    private readonly SettingsStore _settings;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, DeviceInformation> _devices = new(StringComparer.OrdinalIgnoreCase);

    private DeviceWatcher? _watcher;
    private string? _defaultDeviceId;
    private string? _pinnedDeviceId;
    private string? _lostDeviceId;
    private DateTimeOffset? _lostAtUtc;
    private bool _userChangedSinceLoss;
    private bool _initialSelectionApplied;
    private bool _disposed;

    public AudioOutputDeviceManager(AudioPlaybackEngine engine, SettingsStore settings)
    {
        _engine = engine;
        _settings = settings;
        _engine.AudioDeviceInvalidated += OnEngineAudioDeviceInvalidated;
    }

    /// <summary>The device list or the selection changed. Raised on a background thread.</summary>
    public event EventHandler? DevicesChanged;

    /// <summary>A pinned device was lost and playback fell back to the default. Raised on a background thread.</summary>
    public event EventHandler<AudioDeviceLostInfo>? PinnedDeviceLost;

    /// <summary>null = follow the Windows default device.</summary>
    public string? PinnedDeviceId
    {
        get
        {
            lock (_gate)
            {
                return _pinnedDeviceId;
            }
        }
    }

    public IReadOnlyList<AudioOutputDevice> Devices
    {
        get
        {
            lock (_gate)
            {
                return _devices.Values
                    .Where(d => d.IsEnabled)
                    .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(d => new AudioOutputDevice(
                        d.Id,
                        d.Name,
                        string.Equals(d.Id, _defaultDeviceId, StringComparison.OrdinalIgnoreCase)))
                    .ToArray();
            }
        }
    }

    public string? DefaultDeviceName
    {
        get
        {
            lock (_gate)
            {
                return _defaultDeviceId is not null && _devices.TryGetValue(_defaultDeviceId, out var info) ? info.Name : null;
            }
        }
    }

    public void Start()
    {
        if (_watcher is not null || _disposed)
        {
            return;
        }

        try
        {
            _defaultDeviceId = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
        }
        catch
        {
            _defaultDeviceId = null;
        }

        MediaDevice.DefaultAudioRenderDeviceChanged += OnDefaultAudioRenderDeviceChanged;

        _watcher = DeviceInformation.CreateWatcher(MediaDevice.GetAudioRenderSelector());
        // Added, Removed and Updated must all be subscribed or the watcher stops after the initial enumeration.
        _watcher.Added += OnDeviceAdded;
        _watcher.Removed += OnDeviceRemoved;
        _watcher.Updated += OnDeviceUpdated;
        _watcher.EnumerationCompleted += OnEnumerationCompleted;
        _watcher.Start();
    }

    /// <summary>Pins a device (or follows the default with null). Persisted as the user's preference.</summary>
    public async Task SelectDeviceAsync(string? deviceId)
    {
        lock (_gate)
        {
            _pinnedDeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
            _userChangedSinceLoss = true;
            _lostDeviceId = null;
            _lostAtUtc = null;
        }

        _settings.Update(s => s with { PreferredAudioDeviceId = _pinnedDeviceId });
        await _engine.SetAudioDeviceAsync(_pinnedDeviceId).ConfigureAwait(false);
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnEnumerationCompleted(DeviceWatcher sender, object args)
    {
        ApplyInitialSelection();
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Re-applies the saved preference once the device list is known.</summary>
    private void ApplyInitialSelection()
    {
        string? preferred;
        lock (_gate)
        {
            if (_initialSelectionApplied)
            {
                return;
            }

            _initialSelectionApplied = true;
            preferred = _settings.Current.PreferredAudioDeviceId;
            if (string.IsNullOrWhiteSpace(preferred) || !_devices.ContainsKey(preferred))
            {
                // Not connected right now: follow the default, and pin it again if it shows up soon.
                if (!string.IsNullOrWhiteSpace(preferred))
                {
                    _lostDeviceId = preferred;
                    _lostAtUtc = DateTimeOffset.UtcNow;
                    _userChangedSinceLoss = false;
                }

                return;
            }

            _pinnedDeviceId = preferred;
        }

        _ = _engine.SetAudioDeviceAsync(preferred);
    }

    private void OnDeviceAdded(DeviceWatcher sender, DeviceInformation info)
    {
        bool reselect;
        lock (_gate)
        {
            _devices[info.Id] = info;
            reselect = _initialSelectionApplied &&
                       _pinnedDeviceId is null &&
                       AudioDeviceRecoveryPolicy.ShouldAutoReturn(_lostDeviceId, _lostAtUtc, info.Id, DateTimeOffset.UtcNow, _userChangedSinceLoss);
            if (reselect)
            {
                _pinnedDeviceId = info.Id;
                _lostDeviceId = null;
                _lostAtUtc = null;
            }
        }

        if (reselect)
        {
            Core.DiagLog.Write("AudioDevice", $"Pinned device '{info.Name}' returned; selecting it again");
            _ = _engine.SetAudioDeviceAsync(info.Id);
        }

        if (_initialSelectionApplied)
        {
            DevicesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate update)
    {
        lock (_gate)
        {
            if (_devices.TryGetValue(update.Id, out var info))
            {
                info.Update(update);
            }
        }

        if (_initialSelectionApplied)
        {
            DevicesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async void OnDeviceRemoved(DeviceWatcher sender, DeviceInformationUpdate update)
    {
        try
        {
            string? removedName;
            lock (_gate)
            {
                removedName = _devices.TryGetValue(update.Id, out var info) ? info.Name : null;
                _devices.Remove(update.Id);
            }

            DevicesChanged?.Invoke(this, EventArgs.Empty);

            if (!AudioDeviceRecoveryPolicy.IsPinnedDeviceRemoval(PinnedDeviceId, update.Id))
            {
                return;
            }

            // Bluetooth A2DP → HFP switches re-enumerate the endpoint; wait before calling it an unplug.
            await Task.Delay(AudioDeviceRecoveryPolicy.RemovalDebounce).ConfigureAwait(false);
            lock (_gate)
            {
                if (_devices.ContainsKey(update.Id) || !AudioDeviceRecoveryPolicy.IsPinnedDeviceRemoval(_pinnedDeviceId, update.Id))
                {
                    return;
                }
            }

            await FallBackToDefaultAsync(update.Id, removedName ?? Core.Loc.Get("AudioOutput_UnknownDevice"), resetEngineDevice: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Core.DiagLog.Write("AudioDevice", $"Removal handling failed: {ex.Message}");
        }
    }

    private void OnEngineAudioDeviceInvalidated(object? sender, EventArgs e)
    {
        // The engine already reset the pipeline and parked the track (paused) on the default device.
        string? lostId;
        string name;
        lock (_gate)
        {
            lostId = _pinnedDeviceId;
            name = lostId is not null && _devices.TryGetValue(lostId, out var info) ? info.Name : Core.Loc.Get("AudioOutput_UnknownDevice");
        }

        if (lostId is null)
        {
            return;
        }

        _ = FallBackToDefaultAsync(lostId, name, resetEngineDevice: false);
    }

    private async Task FallBackToDefaultAsync(string lostDeviceId, string lostName, bool resetEngineDevice)
    {
        lock (_gate)
        {
            if (!string.Equals(_pinnedDeviceId, lostDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _pinnedDeviceId = null;
            _lostDeviceId = lostDeviceId;
            _lostAtUtc = DateTimeOffset.UtcNow;
            _userChangedSinceLoss = false;
        }

        var wasPlaying = _engine.CurrentSnapshot.Status is PlaybackStatus.Playing or PlaybackStatus.Buffering;
        var pauseOnRemoval = _settings.Current.PauseOnAudioDeviceRemoval;
        Core.DiagLog.Write("AudioDevice", $"Pinned device '{lostName}' lost; wasPlaying={wasPlaying}, pause={pauseOnRemoval}");

        if (wasPlaying && pauseOnRemoval)
        {
            // Avoid blasting the laptop speakers when headphones drop.
            await _engine.PauseAsync().ConfigureAwait(false);
        }

        if (resetEngineDevice)
        {
            await _engine.SetAudioDeviceAsync(null).ConfigureAwait(false);
        }
        else if (wasPlaying && !pauseOnRemoval)
        {
            // The pipeline was rebuilt paused; keep playing on the default device as the user asked.
            await _engine.PlayAsync().ConfigureAwait(false);
        }

        PinnedDeviceLost?.Invoke(this, new AudioDeviceLostInfo(lostName, wasPlaying && pauseOnRemoval));
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDefaultAudioRenderDeviceChanged(object? sender, DefaultAudioRenderDeviceChangedEventArgs args)
    {
        if (args.Role != AudioDeviceRole.Default)
        {
            return;
        }

        lock (_gate)
        {
            _defaultDeviceId = args.Id;
        }

        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _engine.AudioDeviceInvalidated -= OnEngineAudioDeviceInvalidated;
        MediaDevice.DefaultAudioRenderDeviceChanged -= OnDefaultAudioRenderDeviceChanged;
        if (_watcher is { } watcher)
        {
            watcher.Added -= OnDeviceAdded;
            watcher.Removed -= OnDeviceRemoved;
            watcher.Updated -= OnDeviceUpdated;
            watcher.EnumerationCompleted -= OnEnumerationCompleted;
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
            {
                watcher.Stop();
            }

            _watcher = null;
        }
    }
}
