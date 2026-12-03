using Boombox.Auth;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Playback;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Boombox.ViewModels;

/// <summary>What the sign-in screen shows. Exactly one at a time.</summary>
public enum AuthGateStage
{
    /// <summary>At startup, while the saved session is read: only the logo.</summary>
    Checking,

    /// <summary>The sign-in button.</summary>
    SignIn,

    /// <summary>Signing in, saving, checking the subscription or signing out.</summary>
    Working,

    /// <summary>Signed in, but without Premium, or the subscription couldn't be checked.</summary>
    Blocked
}

public sealed partial class AuthGateViewModel : ObservableObject
{
    private readonly AuthSessionManager _authSession;
    private readonly EphemeralWebViewLoginService _loginService;
    private readonly IPremiumEntitlementVerifier _premiumVerifier;
    private readonly CodecCapabilityProbe _codecProbe;
    private readonly IAudioPlaybackEngine _playbackEngine;

    private bool _initialized;
    private CancellationTokenSource? _signInCts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChecking))]
    [NotifyPropertyChangedFor(nameof(IsSignIn))]
    [NotifyPropertyChangedFor(nameof(IsWorking))]
    [NotifyPropertyChangedFor(nameof(IsBlocked))]
    public partial AuthGateStage Stage { get; set; }

    public bool IsChecking => Stage == AuthGateStage.Checking;
    public bool IsSignIn => Stage == AuthGateStage.SignIn;
    public bool IsWorking => Stage == AuthGateStage.Working;
    public bool IsBlocked => Stage == AuthGateStage.Blocked;

    /// <summary>What is happening now, while <see cref="Stage"/> is Working.</summary>
    [ObservableProperty]
    public partial string StatusMessage { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    /// <summary>The sign-in window is open, so the sign-in can be cancelled.</summary>
    [ObservableProperty]
    public partial bool CanCancel { get; set; }

    [ObservableProperty]
    public partial string BlockedTitle { get; set; }

    [ObservableProperty]
    public partial string BlockedMessage { get; set; }

    /// <summary>True when the account has no Premium (not when it couldn't be checked).</summary>
    [ObservableProperty]
    public partial bool IsNotSubscribed { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccountInitials))]
    public partial string? AccountDisplayName { get; set; }

    [ObservableProperty]
    public partial string? AccountPhotoUrl { get; set; }

    public string AccountInitials => UiFormat.GetInitials(AccountDisplayName);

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

        Stage = AuthGateStage.Checking;
        StatusMessage = Loc.Get("Auth_CheckingSession");
        BlockedTitle = string.Empty;
        BlockedMessage = string.Empty;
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

        // At startup only the logo shows; after a sign-out or a rejected session, say what happens.
        StatusMessage = Loc.Get("Auth_CheckingSession");
        Stage = forceReset ? AuthGateStage.Working : AuthGateStage.Checking;

        try
        {
            await _codecProbe.ProbeAsync();
            var restored = await _authSession.TryRestoreSessionAsync();
            if (!restored)
            {
                ShowSignIn();
                return;
            }

            // A reset follows a 401 or a sign-out: the cached Premium result can't be trusted,
            // otherwise the shell is shown again and the next API call fails the same way.
            if (forceReset && _authSession.IsInvalidationLoopSuspected)
            {
                ShowSignIn(error: Loc.Get("Auth_SessionRejected"));
                return;
            }

            await VerifyPremiumAndTransitionAsync(forceNetwork: forceReset);
        }
        catch (Exception ex)
        {
            ShowSignIn(error: Loc.Format("Auth_ErrorDetailFormat", Loc.Get("Auth_SessionCheckFailed"), ex.Message));
        }
    }

    [RelayCommand]
    private async Task SignInAsync()
    {
        var dispatcher = App.CurrentApp.UiDispatcher;
        if (dispatcher is null || _signInCts is not null)
        {
            return;
        }

        ErrorMessage = null;
        StatusMessage = Loc.Get("Auth_SignInInPopup");
        Stage = AuthGateStage.Working;

        using var cts = new CancellationTokenSource();
        _signInCts = cts;
        CanCancel = true;
        try
        {
            var owner = App.CurrentApp.MainWindow is { IsClosed: false } window ? window.AppWindow.Id : (Microsoft.UI.WindowId?)null;
            var result = await _loginService.SignInAsync(dispatcher, owner, cts.Token);
            CanCancel = false;
            if (result is null)
            {
                // The sign-in window was closed.
                ShowSignIn();
                return;
            }

            StatusMessage = Loc.Get("Auth_SavingSession");
            await _authSession.SaveNewSessionAsync(result.Cookies, result.Metadata);
            await VerifyPremiumAndTransitionAsync(forceNetwork: true);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            ShowSignIn();
        }
        catch (Exception ex)
        {
            ShowSignIn(error: Loc.Format("Auth_ErrorDetailFormat", Loc.Get("Auth_SignInFailed"), ex.Message));
        }
        finally
        {
            CanCancel = false;
            _signInCts = null;
        }
    }

    /// <summary>Closes the sign-in window. Saving the session and the subscription check can't be cancelled.</summary>
    [RelayCommand]
    private void CancelSignIn()
    {
        if (CanCancel)
        {
            CanCancel = false;
            _signInCts?.Cancel();
        }
    }

    [RelayCommand]
    private async Task RetryVerifyAsync()
    {
        ErrorMessage = null;
        StatusMessage = Loc.Get("Auth_RecheckingPremium");
        Stage = AuthGateStage.Working;

        try
        {
            await VerifyPremiumAndTransitionAsync(forceNetwork: true);
        }
        catch (Exception ex)
        {
            ShowBlocked(isNotSubscribed: IsNotSubscribed);
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        ErrorMessage = null;
        StatusMessage = Loc.Get("Auth_SigningOut");
        Stage = AuthGateStage.Working;

        try
        {
            await _playbackEngine.StopAsync();
            await _authSession.SignOutAsync();
        }
        finally
        {
            ShowSignIn();
        }
    }

    private async Task VerifyPremiumAndTransitionAsync(bool forceNetwork)
    {
        StatusMessage = Loc.Get("Auth_CheckingPremium");
        Stage = AuthGateStage.Working;
        var verification = await _premiumVerifier.VerifyAsync(forceNetwork);
        AccountDisplayName = _authSession.Metadata?.AccountName;
        AccountPhotoUrl = _authSession.Metadata?.AccountAvatarUrl;

        switch (verification.Status)
        {
            case PremiumStatus.Active:
            case PremiumStatus.GracePeriodOffline:
                AuthenticatedReady?.Invoke(this, EventArgs.Empty);
                break;

            case PremiumStatus.SessionExpired:
                await _authSession.SignOutAsync();
                ShowSignIn(error: Loc.Get("Auth_SessionExpired"));
                break;

            case PremiumStatus.NotSubscribed:
                ShowBlocked(isNotSubscribed: true);
                break;

            default:
                if (_authSession.HasSession)
                {
                    ShowBlocked(isNotSubscribed: false);
                }
                else
                {
                    ShowSignIn(error: Loc.Get("Auth_PremiumUnknown"));
                }

                break;
        }
    }

    private void ShowSignIn(string? error = null)
    {
        AccountDisplayName = null;
        AccountPhotoUrl = null;
        ErrorMessage = error;
        Stage = AuthGateStage.SignIn;
    }

    private void ShowBlocked(bool isNotSubscribed)
    {
        IsNotSubscribed = isNotSubscribed;
        BlockedTitle = Loc.Get(isNotSubscribed ? "Auth_NotSubscribedTitle" : "Auth_PremiumUnknownTitle");
        // Without Premium the title says it all; otherwise say what to try.
        BlockedMessage = isNotSubscribed ? string.Empty : Loc.Get("Auth_PremiumUnknown");
        Stage = AuthGateStage.Blocked;
    }
}
