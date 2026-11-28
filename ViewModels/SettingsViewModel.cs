using System.Collections.ObjectModel;
using Boombox.Auth;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Playback;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace Boombox.ViewModels;

public sealed record AudioDeviceOption(string? Id, string DisplayName);

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AuthSessionManager _authSession;
    private readonly IPremiumEntitlementVerifier _premiumVerifier;
    private readonly AudioPlaybackEngine _playbackEngine;
    private readonly CodecCapabilityProbe _codecProbe;
    private readonly ShellViewModel _shell;

    private bool _suppressDeviceChange;
    private bool _suppressThemeChange;

    public ObservableCollection<AudioDeviceOption> AudioDevices { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccountInitials))]
    public partial string AccountName { get; set; }

    public string AccountInitials => UiFormat.GetInitials(AccountName);

    [ObservableProperty]
    public partial string PremiumSummary { get; set; }

    [ObservableProperty]
    public partial string CodecCapabilitySummary { get; set; }

    [ObservableProperty]
    public partial int SelectedThemeIndex { get; set; }

    [ObservableProperty]
    public partial int SelectedCodecIndex { get; set; }

    [ObservableProperty]
    public partial bool EnableLoudnessNormalization { get; set; }

    [ObservableProperty]
    public partial int SelectedAudioDeviceIndex { get; set; }

    [ObservableProperty]
    public partial bool IsVerifyingAccount { get; set; }

    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    public SettingsViewModel(
        AuthSessionManager authSession,
        IPremiumEntitlementVerifier premiumVerifier,
        AudioPlaybackEngine playbackEngine,
        CodecCapabilityProbe codecProbe,
        ShellViewModel shell)
    {
        _authSession = authSession;
        _premiumVerifier = premiumVerifier;
        _playbackEngine = playbackEngine;
        _codecProbe = codecProbe;
        _shell = shell;

        AccountName = !string.IsNullOrWhiteSpace(_authSession.Metadata?.AccountName)
            ? _authSession.Metadata.AccountName
            : "boombox 사용자";
        PremiumSummary = FormatPremiumStatus(_authSession.LastPremiumVerification);
        CodecCapabilitySummary = _codecProbe.IsOpusSupported
            ? "Opus 256kbps 네이티브 디코딩 지원 (WebM 48kHz)"
            : "Opus 코덱 미감지 (AAC 폴백 모드)";

        _suppressThemeChange = true;
        SelectedThemeIndex = (App.CurrentApp.MainWindow?.CurrentTheme ?? ElementTheme.Default) switch
        {
            ElementTheme.Light => 1,
            ElementTheme.Dark => 2,
            _ => 0
        };
        _suppressThemeChange = false;

        SelectedCodecIndex = _playbackEngine.CodecPreference == CodecPreference.OpusFirst ? 0 : 1;
        EnableLoudnessNormalization = _playbackEngine.EnableLoudnessNormalization;
    }

    public async Task LoadAudioDevicesAsync()
    {
        _suppressDeviceChange = true;
        try
        {
            AudioDevices.Clear();
            var defaultOption = new AudioDeviceOption(null, "시스템 기본 오디오 장치");
            AudioDevices.Add(defaultOption);

            var activeId = _playbackEngine.CurrentSnapshot.ActiveAudioDeviceId;
            var selectedIdx = 0;

            var devices = await DeviceInformation.FindAllAsync(MediaDevice.GetAudioRenderSelector());
            foreach (var device in devices)
            {
                var option = new AudioDeviceOption(device.Id, device.Name);
                AudioDevices.Add(option);
                if (!string.IsNullOrEmpty(activeId) &&
                    string.Equals(activeId, device.Id, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIdx = AudioDevices.Count - 1;
                }
            }

            SelectedAudioDeviceIndex = selectedIdx;
        }
        catch
        {
            if (AudioDevices.Count == 0)
            {
                var defaultOption = new AudioDeviceOption(null, "시스템 기본 오디오 장치");
                AudioDevices.Add(defaultOption);
                SelectedAudioDeviceIndex = 0;
            }
        }
        finally
        {
            _suppressDeviceChange = false;
        }
    }

    partial void OnSelectedThemeIndexChanged(int value)
    {
        if (_suppressThemeChange)
        {
            return;
        }

        var theme = value switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        App.CurrentApp.MainWindow?.ApplyTheme(theme);
    }

    partial void OnSelectedCodecIndexChanged(int value)
    {
        _playbackEngine.CodecPreference = value == 0 ? CodecPreference.OpusFirst : CodecPreference.AacFirst;
    }

    partial void OnEnableLoudnessNormalizationChanged(bool value)
    {
        _playbackEngine.EnableLoudnessNormalization = value;
    }

    partial void OnSelectedAudioDeviceIndexChanged(int value)
    {
        if (_suppressDeviceChange || value < 0 || value >= AudioDevices.Count)
        {
            return;
        }

        _ = _playbackEngine.SetAudioDeviceAsync(AudioDevices[value].Id);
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
