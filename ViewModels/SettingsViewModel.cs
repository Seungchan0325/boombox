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
    private readonly CodecCapabilityProbe _codecProbe;
    private readonly SettingsStore _settingsStore;
    private readonly ShellViewModel _shell;
    private readonly AudioOutputDeviceManager _outputDevices;
    private readonly StartupTaskService _startupTask;
    private readonly StreamCacheRepository _streamCache;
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

    [ObservableProperty]
    public partial string PremiumSummary { get; set; }

    [ObservableProperty]
    public partial string CodecCapabilitySummary { get; set; }

    [ObservableProperty]
    public partial int SelectedThemeIndex { get; set; }

    [ObservableProperty]
    public partial int SelectedCodecIndex { get; set; }

    // Index = (int)AudioQuality: 0 High, 1 Normal, 2 Low.
    [ObservableProperty]
    public partial int SelectedStreamingQualityIndex { get; set; }

    [ObservableProperty]
    public partial int SelectedOfflineQualityIndex { get; set; }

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
        CodecCapabilityProbe codecProbe,
        SettingsStore settingsStore,
        ShellViewModel shell,
        AudioOutputDeviceManager outputDevices,
        StartupTaskService startupTask,
        StreamCacheRepository streamCache)
    {
        _streamCache = streamCache;
        CacheUsageText = string.Empty;
        _outputDevices = outputDevices;
        _startupTask = startupTask;
        StartupDescription = "로그인 시 트레이에서 조용히 시작";
        _authSession = authSession;
        _premiumVerifier = premiumVerifier;
        _playbackEngine = playbackEngine;
        _codecProbe = codecProbe;
        _settingsStore = settingsStore;
        _shell = shell;

        AccountName = !string.IsNullOrWhiteSpace(_authSession.Metadata?.AccountName)
            ? _authSession.Metadata.AccountName
            : "boombox 사용자";
        PremiumSummary = FormatPremiumStatus(_authSession.LastPremiumVerification);
        CodecCapabilitySummary = "코덱 지원 여부 확인 중…";

        var saved = _settingsStore.Current;
        _suppressSettingWrite = true;
        SelectedThemeIndex = saved.Theme switch
        {
            "Light" => 1,
            "Dark" => 2,
            _ => 0
        };
        SelectedCodecIndex = saved.CodecPreference == CodecPreference.OpusFirst ? 0 : 1;
        SelectedStreamingQualityIndex = (int)saved.StreamingQuality;
        SelectedOfflineQualityIndex = (int)saved.OfflineQuality;
        EnableOfflineAutoSync = saved.EnableOfflinePlaylistAutoSync;
        SelectedCacheLimitIndex = Array.IndexOf(CacheLimits, saved.SmartCacheMaxBytes);
        EnableLoudnessNormalization = saved.EnableLoudnessNormalization;
        MinimizeToTrayOnClose = saved.MinimizeToTrayOnClose;
        EnableBackgroundTrackToasts = saved.EnableBackgroundTrackToasts;
        PauseOnAudioDeviceRemoval = saved.PauseOnAudioDeviceRemoval;
        _suppressSettingWrite = false;
    }

    public async Task RefreshCodecCapabilityAsync()
    {
        try
        {
            await _codecProbe.ProbeAsync();
        }
        catch
        {
            // ProbeAsync already swallows query failures; fall through to the fallback text.
        }

        CodecCapabilitySummary = _codecProbe.IsOpusSupported
            ? "Opus 256kbps 네이티브 디코딩 지원 (WebM 48kHz)"
            : "Opus 코덱 미감지 (AAC 폴백 모드)";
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

    partial void OnSelectedStreamingQualityIndexChanged(int value)
    {
        if (_suppressSettingWrite || value < 0 || value > (int)AudioQuality.Low)
        {
            return;
        }

        var quality = (AudioQuality)value;
        _playbackEngine.StreamingQuality = quality;
        _settingsStore.Update(s => s with { StreamingQuality = quality });
    }

    partial void OnSelectedCodecIndexChanged(int value)
    {
        if (_suppressSettingWrite)
        {
            return;
        }

        var pref = value == 0 ? CodecPreference.OpusFirst : CodecPreference.AacFirst;
        _playbackEngine.CodecPreference = pref;
        _settingsStore.Update(s => s with { CodecPreference = pref });
    }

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
            _shell.RefreshAccountSummary();
            StatusMessage = result.Reason ?? $"구독 상태 확인 완료: {result.Status}";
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

    private static string FormatPremiumStatus(PremiumVerificationResult? result)
    {
        if (result is null)
        {
            return "상태 미확인";
        }

        return result.Status switch
        {
            PremiumStatus.Active => "YouTube Premium 활성 (256kbps 스트리밍 가능)",
            PremiumStatus.GracePeriodOffline => "YouTube Premium 오프라인 유예 상태",
            PremiumStatus.NotSubscribed => "YouTube Premium 미구독 계정",
            PremiumStatus.SessionExpired => "세션 만료 (재로그인 필요)",
            _ => result.Reason ?? "확인 불가"
        };
    }
}
