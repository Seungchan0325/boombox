using System.ComponentModel;
using Boombox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Views;

public sealed partial class AuthGateView : UserControl
{
    public AuthGateViewModel ViewModel { get; }
    public TitleBar ViewTitleBar => AuthTitleBar;

    public AuthGateView()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<AuthGateViewModel>();
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            QueueFocusStageAction();
        };
        Unloaded += (_, _) => ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    /// <summary>
    /// Call while the gate is still in the window, before it is dropped. See
    /// <see cref="Helpers.TitleBarIcon.Release"/> for why the icon has to go first.
    /// </summary>
    public void ReleaseTitleBar() => Helpers.TitleBarIcon.Release(AuthTitleBar);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AuthGateViewModel.Stage):
                QueueFocusStageAction();
                break;

            case nameof(AuthGateViewModel.StatusMessage):
                // A text change alone isn't announced; the live region needs the event.
                if (ViewModel.IsWorking &&
                    FrameworkElementAutomationPeer.FromElement(StatusText) is { } peer)
                {
                    peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
                }

                break;
        }
    }

    /// <summary>
    /// Keyboard and screen reader users land on the stage's main action instead of on something
    /// that was just hidden. Low priority: after the bindings show the stage, and after a closing
    /// flyout (the account menu that signed out) has handed focus back.
    /// </summary>
    private void QueueFocusStageAction()
        => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FocusStageAction);

    private void FocusStageAction()
    {
        Control? target = ViewModel.Stage switch
        {
            AuthGateStage.SignIn => SignInButton,
            AuthGateStage.Blocked => VerifyPremiumButton,

            // Not while signing in: focusing anything here would activate this window and put it
            // in front of the sign-in window.
            _ => null
        };
        target?.Focus(FocusState.Programmatic);
    }
}
