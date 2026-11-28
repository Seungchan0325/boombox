using Boombox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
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
    }
}
