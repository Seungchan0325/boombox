using Boombox.Auth;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Playback;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Boombox.ViewModels;

public sealed partial class AuthGateViewModel : ObservableObject
{
    private readonly AuthSessionManager _authSession;
    private readonly EphemeralWebViewLoginService _loginService;
    private readonly IPremiumEntitlementVerifier _premiumVerifier;
    private readonly CodecCapabilityProbe _codecProbe;
    private readonly IAudioPlaybackEngine _playbackEngine;

    private bool _initialized;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsNeedsLogin { get; set; }

    [ObservableProperty]
    public partial bool IsNotPremiumBlocked { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial string? AccountDisplayName { get; set; }

    public AuthGateViewModel(
        AuthSessionManager authSession,
        EphemeralWebViewLoginService loginService,
        IPremiumEntitlementVerifier premiumVerifier,
        CodecCapabilityProbe codecProbe,
        IAudioPlaybackEngine playbackEngine)
    {
        _authSession = authSession;
        _loginService = loginService;
        _premiumVerifier = premiumVerifier;
        _codecProbe = codecProbe;
        _playbackEngine = playbackEngine;

        IsBusy = true;
        StatusMessage = "세션 및 구독 상태를 확인하는 중...";
    }

    public event EventHandler? AuthenticatedReady;

    public async Task InitializeAsync(bool forceReset = false)
    {
        if (_initialized && !forceReset)
        {
            return;
        }

        _initialized = true;
        ErrorMessage = null;
        IsNeedsLogin = false;
        IsNotPremiumBlocked = false;
        IsBusy = true;
        StatusMessage = "세션 및 구독 상태를 확인하는 중...";

        try
        {
            await _codecProbe.ProbeAsync();
            var restored = await _authSession.TryRestoreSessionAsync();
            if (!restored)
            {
                IsBusy = false;
                IsNeedsLogin = true;
                StatusMessage = "Google 계정 로그인이 필요합니다.";
                return;
            }

            // A reset follows a 401 or a sign-out: the cached Premium result can't be trusted,
            // otherwise the shell is shown again and the next API call fails the same way.
            if (forceReset && _authSession.IsInvalidationLoopSuspected)
            {
                IsBusy = false;
                IsNeedsLogin = true;
                ErrorMessage = "서버가 저장된 로그인 세션을 계속 거부합니다. 다시 로그인해 주세요.";
                StatusMessage = "Google 계정 로그인이 필요합니다.";
                return;
            }

            await VerifyPremiumAndTransitionAsync(forceNetwork: forceReset);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            IsNeedsLogin = true;
            ErrorMessage = ex.Message;
            StatusMessage = "세션 확인 중 오류가 발생했습니다.";
        }
    }

    [RelayCommand]
    private async Task SignInAsync()
    {
        var dispatcher = App.CurrentApp.UiDispatcher;
        if (dispatcher is null)
        {
            return;
        }

        ErrorMessage = null;
        IsNeedsLogin = false;
        IsNotPremiumBlocked = false;
        IsBusy = true;
        StatusMessage = "격리 WebView2 팝업 창에서 Google 계정에 로그인해 주세요...";

        try
        {
            var result = await _loginService.SignInAsync(dispatcher);
            if (result is null)
            {
                IsBusy = false;
                IsNeedsLogin = true;
                StatusMessage = "로그인이 취소되었습니다.";
                return;
            }

            StatusMessage = "인증 쿠키를 DPAPI로 암호화 저장하는 중...";
            await _authSession.SaveNewSessionAsync(result.Cookies, result.Metadata);
            await VerifyPremiumAndTransitionAsync(forceNetwork: true);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            IsNeedsLogin = true;
            ErrorMessage = ex.Message;
            StatusMessage = "로그인에 실패했습니다.";
        }
    }

    [RelayCommand]
    private async Task RetryVerifyAsync()
    {
        ErrorMessage = null;
        IsNeedsLogin = false;
        IsNotPremiumBlocked = false;
        IsBusy = true;
        StatusMessage = "YouTube Premium 구독 상태를 다시 확인하는 중...";

        try
        {
            await VerifyPremiumAndTransitionAsync(forceNetwork: true);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            IsNotPremiumBlocked = true;
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        ErrorMessage = null;
        IsBusy = true;
        StatusMessage = "세션을 정리하는 중...";

        try
        {
            await _playbackEngine.StopAsync();
            await _authSession.SignOutAsync();
        }
        finally
        {
            AccountDisplayName = null;
            IsBusy = false;
            IsNotPremiumBlocked = false;
            IsNeedsLogin = true;
            StatusMessage = "Google 계정으로 다시 로그인해 주세요.";
        }
    }

    private async Task VerifyPremiumAndTransitionAsync(bool forceNetwork)
    {
        StatusMessage = "YouTube Premium 구독 상태를 확인하는 중...";
        var verification = await _premiumVerifier.VerifyAsync(forceNetwork);
        AccountDisplayName = _authSession.Metadata?.AccountName;

        switch (verification.Status)
        {
            case PremiumStatus.Active:
            case PremiumStatus.GracePeriodOffline:
                IsBusy = false;
                IsNeedsLogin = false;
                IsNotPremiumBlocked = false;
                AuthenticatedReady?.Invoke(this, EventArgs.Empty);
                break;

            case PremiumStatus.SessionExpired:
                await _authSession.SignOutAsync();
                IsBusy = false;
                IsNeedsLogin = true;
                IsNotPremiumBlocked = false;
                ErrorMessage = verification.Reason ?? "세션이 만료되었습니다. 다시 로그인해 주세요.";
                break;

            case PremiumStatus.NotSubscribed:
                IsBusy = false;
                IsNeedsLogin = false;
                IsNotPremiumBlocked = true;
                StatusMessage = verification.Reason ?? "이 계정은 YouTube Premium 구독이 활성화되어 있지 않습니다.";
                break;

            default:
                IsBusy = false;
                IsNeedsLogin = !_authSession.HasSession;
                IsNotPremiumBlocked = _authSession.HasSession;
                ErrorMessage = verification.Reason ?? "구독 상태를 확인할 수 없습니다. 네트워크 상태를 확인한 뒤 다시 시도해 주세요.";
                break;
        }
    }
}
