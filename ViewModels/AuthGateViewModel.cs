using Boombox.Auth;
using Boombox.Core;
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
        StatusMessage = Loc.Get("Auth_CheckingSession");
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
        StatusMessage = Loc.Get("Auth_CheckingSession");

        try
        {
            await _codecProbe.ProbeAsync();
            var restored = await _authSession.TryRestoreSessionAsync();
            if (!restored)
            {
                IsBusy = false;
                IsNeedsLogin = true;
                StatusMessage = Loc.Get("Auth_SignInRequired");
                return;
            }

            // A reset follows a 401 or a sign-out: the cached Premium result can't be trusted,
            // otherwise the shell is shown again and the next API call fails the same way.
            if (forceReset && _authSession.IsInvalidationLoopSuspected)
            {
                IsBusy = false;
                IsNeedsLogin = true;
                ErrorMessage = Loc.Get("Auth_SessionRejected");
                StatusMessage = Loc.Get("Auth_SignInRequired");
                return;
            }

            await VerifyPremiumAndTransitionAsync(forceNetwork: forceReset);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            IsNeedsLogin = true;
            ErrorMessage = ex.Message;
            StatusMessage = Loc.Get("Auth_SessionCheckFailed");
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
        StatusMessage = Loc.Get("Auth_SignInInPopup");

        try
        {
            var result = await _loginService.SignInAsync(dispatcher);
            if (result is null)
            {
                IsBusy = false;
                IsNeedsLogin = true;
                StatusMessage = Loc.Get("Auth_SignInCanceled");
                return;
            }

            StatusMessage = Loc.Get("Auth_SavingSession");
            await _authSession.SaveNewSessionAsync(result.Cookies, result.Metadata);
            await VerifyPremiumAndTransitionAsync(forceNetwork: true);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            IsNeedsLogin = true;
            ErrorMessage = ex.Message;
            StatusMessage = Loc.Get("Auth_SignInFailed");
        }
    }

    [RelayCommand]
    private async Task RetryVerifyAsync()
    {
        ErrorMessage = null;
        IsNeedsLogin = false;
        IsNotPremiumBlocked = false;
        IsBusy = true;
        StatusMessage = Loc.Get("Auth_RecheckingPremium");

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
        StatusMessage = Loc.Get("Auth_SigningOut");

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
            StatusMessage = Loc.Get("Auth_SignInAgain");
        }
    }

    private async Task VerifyPremiumAndTransitionAsync(bool forceNetwork)
    {
        StatusMessage = Loc.Get("Auth_CheckingPremium");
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
                ErrorMessage = Loc.Get("Auth_SessionExpired");
                break;

            case PremiumStatus.NotSubscribed:
                IsBusy = false;
                IsNeedsLogin = false;
                IsNotPremiumBlocked = true;
                StatusMessage = Loc.Get("Auth_NotSubscribed");
                break;

            default:
                IsBusy = false;
                IsNeedsLogin = !_authSession.HasSession;
                IsNotPremiumBlocked = _authSession.HasSession;
                ErrorMessage = Loc.Get("Auth_PremiumUnknown");
                break;
        }
    }
}
