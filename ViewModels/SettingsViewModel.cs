using System.Collections.ObjectModel;
using Boombox.Auth;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Integration;
using Boombox.Playback;
using Boombox.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;

namespace Boombox.ViewModels;

public sealed record AudioDeviceOption(string? Id, string DisplayName)
{
    // ComboBox items are announced via ToString(); the record default would read out both fields.
    public override string ToString() => DisplayName;
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AuthSessionManager _authSession;
    private readonly IPremiumEntitlementVerifier _premiumVerifier;
    private readonly AudioPlaybackEngine _playbackEngine;
    private readonly SettingsStore _settingsStore;
    private readonly ShellViewModel _shell;
    private readonly AudioOutputDeviceManager _outputDevices;
    private readonly StartupTaskService _startupTask;
    private readonly StreamCacheRepository _streamCache;
    private readonly DataSaverMonitor _dataSaver;
    private bool _suppressStartupWrite;

    private bool _suppressDeviceChange;
    private bool _suppressSettingWrite;

    // Same order as the ComboBox items in SettingsPage.xaml.
    private static readonly long[] CacheLimits =
    [
        512L * 1024 * 1024,
        1L * 1024 * 1024 * 1024,
        2L * 1024 * 1024 * 1024,
        5L * 1024 * 1024 * 1024,
        10L * 1024 * 1024 * 1024
    ];

    public ObservableCollection<AudioDeviceOption> AudioDevices { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccountInitials))]
    public partial string AccountName { get; set; }

    public string AccountInitials => UiFormat.GetInitials(AccountName);

    public string? AccountPhotoUrl => _authSession.Metadata?.AccountAvatarUrl;

    public string AppVersion { get; } = ReadAppVersion();

    [ObservableProperty]
    public partial string PremiumSummary { get; set; }

    [ObservableProperty]
    public partial int SelectedThemeIndex { get; set; }

    // Index into AppLanguageSetting.Options.
    [ObservableProperty]
    public partial int SelectedLanguageIndex { get; set; }

    [ObservableProperty]
    public partial bool IsLanguageRestartNeeded { get; set; }

    // Index = (int)AudioQuality: 0 High, 1 Normal, 2 Low.
    [ObservableProperty]
    public partial int SelectedStreamingQualityIndex { get; set; }

    [ObservableProperty]
    public partial int SelectedOfflineQualityIndex { get; set; }

    // Index = (int)DataSaverMode: 0 Off, 1 metered connections only, 2 always.
    [ObservableProperty]
    public partial int SelectedDataSaverIndex { get; set; }

    /// <summary>Whether data saver is on right now (setting + connection); shows the InfoBar under its card.</summary>
    [ObservableProperty]
    public partial bool IsDataSaverActive { get; set; }

    [ObservableProperty]
    public partial bool EnableOfflineAutoSync { get; set; }

    [ObservableProperty]
    public partial int SelectedCacheLimitIndex { get; set; }

    [ObservableProperty]
    public partial string CacheUsageText { get; set; }

    [ObservableProperty]
    public partial bool EnableLoudnessNormalization { get; set; }

    [ObservableProperty]
    public partial int SelectedAudioDeviceIndex { get; set; }

    [ObservableProperty]
    public partial bool IsVerifyingAccount { get; set; }

    [ObservableProperty]
    public partial bool MinimizeToTrayOnClose { get; set; }

    [ObservableProperty]
    public partial bool EnableBackgroundTrackToasts { get; set; }

    [ObservableProperty]
    public partial bool PauseOnAudioDeviceRemoval { get; set; }

    [ObservableProperty]
    public partial bool LaunchAtStartup { get; set; }

    [ObservableProperty]
    public partial bool CanToggleStartup { get; set; }

    [ObservableProperty]
    public partial string StartupDescription { get; set; }

    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    public SettingsViewModel(
        AuthSessionManager authSession,
        IPremiumEntitlementVerifier premiumVerifier,
        AudioPlaybackEngine playbackEngine,
        SettingsStore settingsStore,
        ShellViewModel shell,
        AudioOutputDeviceManager outputDevices,
        StartupTaskService startupTask,
        StreamCacheRepository streamCache,
        DataSaverMonitor dataSaver)
    {
        _dataSaver = dataSaver;
        _streamCache = streamCache;
        CacheUsageText = string.Empty;
        _outputDevices = outputDevices;
        _startupTask = startupTask;
        StartupDescription = Loc.Get("Startup_Enabled");
        _authSession = authSession;
        _premiumVerifier = premiumVerifier;
        _playbackEngine = playbackEngine;
        _settingsStore = settingsStore;
        _shell = shell;

        AccountName = CurrentAccountName();
        PremiumSummary = FormatPremiumStatus(_authSession.LastPremiumVerification);

        var saved = _settingsStore.Current;
        _suppressSettingWrite = true;
        SelectedThemeIndex = saved.Theme switch
        {
            "Light" => 1,
            "Dark" => 2,
            _ => 0
        };
        SelectedLanguageIndex = AppLanguageSetting.IndexOf(saved.Language);
        UpdateLanguageRestartNeeded(saved.Language);
        SelectedStreamingQualityIndex = (int)saved.StreamingQuality;
        SelectedOfflineQualityIndex = (int)saved.OfflineQuality;
        SelectedDataSaverIndex = (int)saved.DataSaver;
        RefreshDataSaverStatus();
        EnableOfflineAutoSync = saved.EnableOfflinePlaylistAutoSync;
        SelectedCacheLimitIndex = Array.IndexOf(CacheLimits, saved.SmartCacheMaxBytes);
        EnableLoudnessNormalization = saved.EnableLoudnessNormalization;
        MinimizeToTrayOnClose = saved.MinimizeToTrayOnClose;
        EnableBackgroundTrackToasts = saved.EnableBackgroundTrackToasts;
        PauseOnAudioDeviceRemoval = saved.PauseOnAudioDeviceRemoval;
        _suppressSettingWrite = false;
    }

    public async Task RefreshCacheUsageAsync()
    {
        var bytes = await _streamCache.GetTotalSizeBytesAsync();
        CacheUsageText = Loc.Format("SmartCache_UsageFormat", UiFormat.FormatByteSize(bytes));
    }

    public async Task ClearCacheAsync()
    {
        await _streamCache.ClearSmartCacheAsync();
        await RefreshCacheUsageAsync();
    }

    partial void OnSelectedOfflineQualityIndexChanged(int value)
    {
        if (!_suppressSettingWrite && value is >= 0 and <= (int)AudioQuality.Low)
        {
            _settingsStore.Update(s => s with { OfflineQuality = (AudioQuality)value });
        }
    }

    partial void OnEnableOfflineAutoSyncChanged(bool value)
    {
        if (!_suppressSettingWrite)
        {
            _settingsStore.Update(s => s with { EnableOfflinePlaylistAutoSync = value });
        }
    }

    partial void OnSelectedCacheLimitIndexChanged(int value)
    {
        if (_suppressSettingWrite || value < 0 || value >= CacheLimits.Length)
        {
            return;
        }

        _settingsStore.Update(s => s with { SmartCacheMaxBytes = CacheLimits[value] });
        _ = TrimCacheAsync();
    }

    private async Task TrimCacheAsync()
    {
        await _streamCache.TrimAsync();
        await RefreshCacheUsageAsync();
    }

    public void LoadAudioDevices()
    {
        _suppressDeviceChange = true;
        try
        {
            AudioDevices.Clear();
            var defaultName = _outputDevices.DefaultDeviceName;
            AudioDevices.Add(new AudioDeviceOption(
                null,
                string.IsNullOrWhiteSpace(defaultName)
                    ? Loc.Get("AudioOutput_FollowDefault")
                    : Loc.Format("AudioOutput_FollowDefaultFormat", defaultName)));

            var pinned = _outputDevices.PinnedDeviceId;
            var selectedIdx = 0;
            foreach (var device in _outputDevices.Devices)
            {
                AudioDevices.Add(new AudioDeviceOption(device.Id, device.Name));
                if (!string.IsNullOrEmpty(pinned) && string.Equals(pinned, device.Id, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIdx = AudioDevices.Count - 1;
                }
            }

            SelectedAudioDeviceIndex = selectedIdx;
        }
        finally
        {
            _suppressDeviceChange = false;
        }
    }

    public async Task LoadStartupStateAsync()
    {
        var status = await _startupTask.GetStatusAsync();
        ApplyStartupStatus(status);
    }

    private void ApplyStartupStatus(StartupTaskStatus status)
    {
        _suppressStartupWrite = true;
        try
        {
            LaunchAtStartup = status.IsEnabled;
            CanToggleStartup = status.IsAvailable && status.CanToggle;
            StartupDescription = status.Description;
        }
        finally
        {
            _suppressStartupWrite = false;
        }
    }

    partial void OnLaunchAtStartupChanged(bool value)
    {
        if (_suppressStartupWrite)
        {
            return;
        }

        _ = ToggleStartupAsync(value);
    }

    private async Task ToggleStartupAsync(bool enable)
    {
        var status = await _startupTask.SetEnabledAsync(enable);
        ApplyStartupStatus(status);
    }

    partial void OnMinimizeToTrayOnCloseChanged(bool value)
    {
        if (!_suppressSettingWrite)
        {
            _settingsStore.Update(s => s with { MinimizeToTrayOnClose = value });
        }
    }

    partial void OnEnableBackgroundTrackToastsChanged(bool value)
    {
        if (!_suppressSettingWrite)
        {
            _settingsStore.Update(s => s with { EnableBackgroundTrackToasts = value });
        }
    }

    partial void OnPauseOnAudioDeviceRemovalChanged(bool value)
    {
        if (!_suppressSettingWrite)
        {
            _settingsStore.Update(s => s with { PauseOnAudioDeviceRemoval = value });
        }
    }

    partial void OnSelectedThemeIndexChanged(int value)
    {
        if (_suppressSettingWrite)
        {
            return;
        }

        var (theme, themeName) = value switch
        {
            1 => (ElementTheme.Light, "Light"),
            2 => (ElementTheme.Dark, "Dark"),
            _ => (ElementTheme.Default, "System")
        };

        _settingsStore.Update(s => s with { Theme = themeName });
        App.CurrentApp.MainWindow?.ApplyTheme(theme);
    }

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        if (_suppressSettingWrite || value < 0 || value >= AppLanguageSetting.Options.Count)
        {
            return;
        }

        var language = AppLanguageSetting.Options[value];
        _settingsStore.Update(s => s with { Language = language });
        UpdateLanguageRestartNeeded(language);
    }

    private void UpdateLanguageRestartNeeded(string language)
        => IsLanguageRestartNeeded = AppLanguageSetting.Normalize(language) != AppLanguage.AppliedSetting;

    [RelayCommand]
    private void RestartApp() => App.CurrentApp.MainWindow?.RestartApplication();

    partial void OnSelectedStreamingQualityIndexChanged(int value)
    {
        if (_suppressSettingWrite || value < 0 || value > (int)AudioQuality.Low)
        {
            return;
        }

        // DataSaverMonitor hands the engine the effective quality when the setting changes.
        var quality = (AudioQuality)value;
        _settingsStore.Update(s => s with { StreamingQuality = quality });
    }

    partial void OnSelectedDataSaverIndexChanged(int value)
    {
        if (_suppressSettingWrite || value < 0 || value > (int)DataSaverMode.Always)
        {
            return;
        }

        _settingsStore.Update(s => s with { DataSaver = (DataSaverMode)value });
        RefreshDataSaverStatus();
    }

    /// <summary>Call on the UI thread (also when the network changes while Settings is open).</summary>
    public void RefreshDataSaverStatus()
        => IsDataSaverActive = _dataSaver.IsActive;

    partial void OnEnableLoudnessNormalizationChanged(bool value)
    {
        if (_suppressSettingWrite)
        {
            return;
        }

        _playbackEngine.EnableLoudnessNormalization = value;
        _settingsStore.Update(s => s with { EnableLoudnessNormalization = value });
    }

    partial void OnSelectedAudioDeviceIndexChanged(int value)
    {
        if (_suppressDeviceChange || value < 0 || value >= AudioDevices.Count)
        {
            return;
        }

        _ = _outputDevices.SelectDeviceAsync(AudioDevices[value].Id);
    }

    [RelayCommand]
    private async Task ReverifyPremiumAsync()
    {
        IsVerifyingAccount = true;
        StatusMessage = null;
        try
        {
            var result = await _premiumVerifier.VerifyAsync(forceNetworkCheck: true);
            PremiumSummary = FormatPremiumStatus(result);
            AccountName = CurrentAccountName(); // The check also reads the account's name and photo.
            OnPropertyChanged(nameof(AccountPhotoUrl));
            _shell.RefreshAccountSummary();
            StatusMessage = Loc.Get("Settings_PremiumRechecked");
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsVerifyingAccount = false;
        }
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        await _shell.SignOutCommand.ExecuteAsync(null);
    }

    private string CurrentAccountName()
        => _authSession.Metadata?.AccountName is { } name && !string.IsNullOrWhiteSpace(name)
            ? name
            : Loc.Get("Common_DefaultAccountName");

    private static string ReadAppVersion()
    {
        try
        {
            var version = Windows.ApplicationModel.Package.Current.Id.Version;
            return $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
        }
        catch (InvalidOperationException)
        {
            return string.Empty; // No package identity (unpackaged run).
        }
    }

    private static string FormatPremiumStatus(PremiumVerificationResult? result)
    {
        if (result is null)
        {
            return Loc.Get("Premium_Unchecked");
        }

        return result.Status switch
        {
            PremiumStatus.Active => Loc.Get("Premium_Active"),
            PremiumStatus.GracePeriodOffline => Loc.Get("Premium_Grace"),
            PremiumStatus.NotSubscribed => Loc.Get("Premium_NotSubscribed"),
            PremiumStatus.SessionExpired => Loc.Get("Premium_Expired"),
            _ => Loc.Get("Premium_Unknown")
        };
    }
}
