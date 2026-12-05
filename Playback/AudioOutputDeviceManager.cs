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
public sealed partial class AudioOutputDeviceManager : IDisposable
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
    private bool _enumerationFailed;
    private bool _subscribedDefaultChanged;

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
                var devices = new List<AudioOutputDevice>(_devices.Count);
                foreach (var d in _devices.Values)
                {
                    try
                    {
                        if (!d.IsEnabled)
                        {
                            continue;
                        }

                        devices.Add(new AudioOutputDevice(
                            d.Id,
                            SafeName(d) ?? d.Id,
                            string.Equals(d.Id, _defaultDeviceId, StringComparison.OrdinalIgnoreCase)));
                    }
                    catch (Exception ex)
                    {
                        // A device whose properties cannot be read is left out of the picker.
                        Core.DiagLog.Write("AudioDevice", $"Device properties unavailable: {ex.Message}");
                    }
                }

                devices.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
                return devices;
            }
        }
    }

    public string? DefaultDeviceName
    {
        get
        {
            lock (_gate)
            {
                return _defaultDeviceId is not null && _devices.TryGetValue(_defaultDeviceId, out var info) ? SafeName(info) : null;
            }
        }
    }

    public void Start()
    {
        if (_watcher is not null || _enumerationFailed || _disposed)
        {
            return;
        }

        // A clean or unusual Windows (e.g. Windows Sandbox, no audio endpoints, missing MUI resources)
        // can fail any of these calls. Device enumeration is optional: treat a failure as "no device
        // list" and keep following the system default rather than ending startup.
        try
        {
            _defaultDeviceId = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
        }
        catch (Exception ex)
        {
            _defaultDeviceId = null;
            Core.DiagLog.Write("AudioDevice", $"Default device query failed: {ex.Message}");
        }

        try
        {
            MediaDevice.DefaultAudioRenderDeviceChanged += OnDefaultAudioRenderDeviceChanged;
            _subscribedDefaultChanged = true;
        }
        catch (Exception ex)
        {
            Core.DiagLog.Write("AudioDevice", $"Default device change subscription failed: {ex.Message}");
        }

        DeviceWatcher? watcher = null;
        try
        {
            watcher = DeviceInformation.CreateWatcher(MediaDevice.GetAudioRenderSelector());
            // Added, Removed and Updated must all be subscribed or the watcher stops after the initial enumeration.
            watcher.Added += OnDeviceAdded;
            watcher.Removed += OnDeviceRemoved;
            watcher.Updated += OnDeviceUpdated;
            watcher.EnumerationCompleted += OnEnumerationCompleted;
            _watcher = watcher;
            watcher.Start();
        }
        catch (Exception ex)
        {
            Core.DiagLog.Write("AudioDevice", $"Device enumeration unavailable: {ex.Message}");
            if (watcher is not null)
            {
                DetachWatcher(watcher);
            }

            _watcher = null;
            _enumerationFailed = true;

            // No device list: follow the default device (a saved pin is remembered as "lost").
            ApplyInitialSelection();
        }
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
            Core.DiagLog.Write("AudioDevice", $"Pinned device '{SafeName(info) ?? info.Id}' returned; selecting it again");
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
                try
                {
                    info.Update(update);
                }
                catch (Exception ex)
                {
                    Core.DiagLog.Write("AudioDevice", $"Device update failed: {ex.Message}");
                }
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
                removedName = _devices.TryGetValue(update.Id, out var info) ? SafeName(info) : null;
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

    private void OnEngineAudioDeviceInvalidated(object? sender, bool wasPlaying)
    {
        // The engine already reset the pipeline and parked the track (paused) on the default device;
        // wasPlaying is the state from before that.
        string? lostId;
        string name;
        lock (_gate)
        {
            lostId = _pinnedDeviceId;
            name = (lostId is not null && _devices.TryGetValue(lostId, out var info) ? SafeName(info) : null) ?? Core.Loc.Get("AudioOutput_UnknownDevice");
        }

        if (lostId is null)
        {
            return;
        }

        _ = FallBackToDefaultAsync(lostId, name, resetEngineDevice: false, wasPlaying);
    }

    /// <param name="wasPlayingBeforeLoss">
    /// Known when the engine already rebuilt the pipeline paused (its state now always reads paused);
    /// null reads the engine's current state.
    /// </param>
    private async Task FallBackToDefaultAsync(string lostDeviceId, string lostName, bool resetEngineDevice, bool? wasPlayingBeforeLoss = null)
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

        var wasPlaying = wasPlayingBeforeLoss ?? _engine.CurrentSnapshot.Status is PlaybackStatus.Playing or PlaybackStatus.Buffering;
        var pauseOnRemoval = _settings.Current.PauseOnAudioDeviceRemoval;
        var (resume, reportPaused) = AudioDeviceRecoveryPolicy.AfterPinnedDeviceLoss(wasPlaying, pauseOnRemoval);
        Core.DiagLog.Write("AudioDevice", $"Pinned device '{lostName}' lost; wasPlaying={wasPlaying}, pause={pauseOnRemoval}");

        if (reportPaused && resetEngineDevice)
        {
            // Avoid blasting the laptop speakers when headphones drop. (A rebuilt pipeline is paused already.)
            await _engine.PauseAsync().ConfigureAwait(false);
        }

        if (resetEngineDevice)
        {
            await _engine.SetAudioDeviceAsync(null).ConfigureAwait(false);
        }
        else if (resume)
        {
            // The pipeline was rebuilt paused; keep playing on the default device as the user asked.
            await _engine.PlayAsync().ConfigureAwait(false);
        }

        PinnedDeviceLost?.Invoke(this, new AudioDeviceLostInfo(lostName, reportPaused));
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
        if (_subscribedDefaultChanged)
        {
            try
            {
                MediaDevice.DefaultAudioRenderDeviceChanged -= OnDefaultAudioRenderDeviceChanged;
            }
            catch
            {
                // Ignore: shutting down.
            }
        }

        if (_watcher is { } watcher)
        {
            DetachWatcher(watcher);
            _watcher = null;
        }
    }

    private void DetachWatcher(DeviceWatcher watcher)
    {
        try
        {
            watcher.Added -= OnDeviceAdded;
            watcher.Removed -= OnDeviceRemoved;
            watcher.Updated -= OnDeviceUpdated;
            watcher.EnumerationCompleted -= OnEnumerationCompleted;
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
            {
                watcher.Stop();
            }
        }
        catch (Exception ex)
        {
            Core.DiagLog.Write("AudioDevice", $"Device watcher stop failed: {ex.Message}");
        }
    }

    /// <summary>Device names come from MUI resources that a clean or unusual Windows may fail to load.</summary>
    private static string? SafeName(DeviceInformation info)
    {
        try
        {
            return string.IsNullOrWhiteSpace(info.Name) ? null : info.Name;
        }
        catch (Exception ex)
        {
            Core.DiagLog.Write("AudioDevice", $"Device name unavailable: {ex.Message}");
            return null;
        }
    }
}
