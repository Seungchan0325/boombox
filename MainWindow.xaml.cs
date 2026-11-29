using Boombox.Auth;
using Boombox.ViewModels;
using Boombox.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Boombox;

public sealed partial class MainWindow : Window
{
    private readonly AuthGateViewModel _authGateViewModel;
    private readonly ShellViewModel _shellViewModel;
    private readonly AuthSessionManager _authSession;

    private AuthGateView? _authGateView;
    private ShellView? _shellView;
    // Search-and-play request (--play-query) waiting for the shell to be shown.
    private string? _pendingPlayQuery;

    public ElementTheme CurrentTheme => RootContainer.RequestedTheme;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon("Assets/AppIcon.ico");

        ConfigureInitialWindowBounds();

        var services = App.CurrentApp.Services;
        _authGateViewModel = services.GetRequiredService<AuthGateViewModel>();
        _shellViewModel = services.GetRequiredService<ShellViewModel>();
        _authSession = services.GetRequiredService<AuthSessionManager>();

        _authGateViewModel.AuthenticatedReady += OnAuthenticatedReady;
        _shellViewModel.SignedOutRequested += OnSignedOutRequested;
        _authSession.SessionInvalidated += OnSessionInvalidated;
        Closed += MainWindow_Closed;
        RootContainer.ActualThemeChanged += (_, _) => UpdateCaptionButtonColors();
        _pendingPlayQuery = App.CurrentApp.InitialPlayQuery;

        ShowAuthGate();
        _ = _authGateViewModel.InitializeAsync();
    }

    public void AttachTitleBar(TitleBar titleBar, TitleBarHeightOption heightOption)
    {
        SetTitleBar(titleBar);
        AppWindow.TitleBar.PreferredHeightOption = heightOption;
    }

    public void ApplyTheme(ElementTheme theme)
    {
        RootContainer.RequestedTheme = theme;
        UpdateCaptionButtonColors();
    }

    /// <summary>
    /// The caption buttons (minimize/maximize/close) are drawn by the system from AppWindow.TitleBar,
    /// which follows the OS theme, not the app's RequestedTheme. Match them to the theme the app
    /// content actually uses, or e.g. white glyphs end up on a light title bar.
    /// </summary>
    private void UpdateCaptionButtonColors()
    {
        var titleBar = AppWindow.TitleBar;
        var isDark = RootContainer.ActualTheme == ElementTheme.Dark;
        var foreground = isDark ? Colors.White : Colors.Black;
        byte Alpha(double opacity) => (byte)Math.Round(opacity * 255);
        Windows.UI.Color Tint(double opacity) => ColorHelper.FromArgb(Alpha(opacity), foreground.R, foreground.G, foreground.B);

        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = Tint(0.45);
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonHoverBackgroundColor = Tint(isDark ? 0.06 : 0.04);
        titleBar.ButtonPressedForegroundColor = Tint(0.8);
        titleBar.ButtonPressedBackgroundColor = Tint(isDark ? 0.04 : 0.02);
    }

    private void ShowAuthGate()
    {
        _authGateView ??= new AuthGateView();
        RootHost.Content = _authGateView;
        AttachTitleBar(_authGateView.ViewTitleBar, TitleBarHeightOption.Standard);
    }

    private void ShowShell()
    {
        _shellViewModel.RefreshAccountSummary();
        _shellView ??= new ShellView();
        RootHost.Content = _shellView;
        AttachTitleBar(_shellView.ViewTitleBar, TitleBarHeightOption.Tall);

        ConsumePendingPlayQuery();
    }

    /// <summary>Runs a --play-query now if the shell is showing, otherwise once it is.</summary>
    public void RequestPlayQuery(string query)
    {
        _pendingPlayQuery = query;
        ConsumePendingPlayQuery();
    }

    private void ConsumePendingPlayQuery()
    {
        if (RootHost.Content is ShellView shell && !string.IsNullOrWhiteSpace(_pendingPlayQuery))
        {
            var query = _pendingPlayQuery;
            _pendingPlayQuery = null;
            shell.LaunchInitialPlayQuery(query);
        }
    }

    private void OnAuthenticatedReady(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(ShowShell);
    }

    private void OnSignedOutRequested(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ShowAuthGate();
            DiscardShell();
            _ = _authGateViewModel.InitializeAsync(forceReset: true);
        });
    }

    private void OnSessionInvalidated(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (RootHost.Content is not AuthGateView)
            {
                ShowAuthGate();
                DiscardShell();
                _ = _authGateViewModel.InitializeAsync(forceReset: true);
            }
        });
    }

    /// <summary>
    /// Drops the shell after sign-out or session loss. The next sign-in (possibly another
    /// account) builds a new one instead of reusing the old pages, back stack and bindings.
    /// </summary>
    private void DiscardShell()
    {
        _shellView?.Teardown();
        _shellView = null;
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _authGateViewModel.AuthenticatedReady -= OnAuthenticatedReady;
        _shellViewModel.SignedOutRequested -= OnSignedOutRequested;
        _authSession.SessionInvalidated -= OnSessionInvalidated;

        App.CurrentApp.ShutdownServices();
    }

    private void ConfigureInitialWindowBounds()
    {
        var hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        var scale = PInvoke.GetDpiForWindow(new HWND(hwnd)) / 96.0;
        if (scale <= 0)
        {
            scale = 1.0;
        }

        var targetW = (int)(1280 * scale);
        var targetH = (int)(820 * scale);

        var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (displayArea is not null)
        {
            var work = displayArea.WorkArea;
            targetW = Math.Min(targetW, Math.Max(800, work.Width - 40));
            targetH = Math.Min(targetH, Math.Max(600, work.Height - 40));

            var x = work.X + Math.Max(0, (work.Width - targetW) / 2);
            var y = work.Y + Math.Max(0, (work.Height - targetH) / 2);
            AppWindow.MoveAndResize(new RectInt32(x, y, targetW, targetH));
            return;
        }

        AppWindow.Resize(new SizeInt32(targetW, targetH));
    }
}
