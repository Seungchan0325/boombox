using Boombox.Auth;
using Boombox.Core.Abstractions;
using Boombox.Integration;
using Boombox.Storage;
using Boombox.ViewModels;
using Boombox.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Boombox;

public sealed partial class MainWindow : Window, ITrayWindowHost, IShellCommandTarget
{
    // PerfLog: the first shell shown in this process (sign-out and back builds it again).
    private static bool s_perfShellLogged;

    /// <summary>Compact Overlay size in DIPs (04-app-architecture.md §4.3); scaled to physical pixels on resize.</summary>
    private const int MiniPlayerWidthDip = 360;
    private const int MiniPlayerHeightDip = 156;

    private readonly AuthGateViewModel _authGateViewModel;
    private readonly ShellViewModel _shellViewModel;
    private readonly AuthSessionManager _authSession;
    private readonly EphemeralWebViewLoginService _loginService;
    private readonly SettingsStore _settings;
    private readonly IdleMemoryController _idle;
    private readonly nint _hwnd;
    private readonly ThemeSettings _themeSettings; // Kept alive for its Changed event.

    private AuthGateView? _authGateView;
    private ShellView? _shellView;
    // Search-and-play request (--play-query) waiting for the shell to be shown.
    private string? _pendingPlayQuery;
    private MiniPlayerView? _miniPlayerView;
    private WindowsShellIntegration? _shellIntegration;
    private bool _isSignedIn;
    private bool _isMiniPlayer;
    private bool _quitRequested;
    private bool _restartRequested;
    private bool _isClosed;
    private bool _quitPrepared;
    private double _minimumSizeScale;
    private RectInt32? _overlappedBounds;
    private bool _overlappedWasMaximized;
    private JumpTarget? _pendingJump;
    private UIElement? _nowPlayingDragRegion;

    public ElementTheme CurrentTheme => RootContainer.RequestedTheme;
    public bool IsMiniPlayer => _isMiniPlayer;
    public bool CanUseMiniPlayer => _isSignedIn;

    /// <summary>
    /// True once the window has closed. Its content still gets Unloaded, LayoutUpdated and other
    /// events while it is torn down, but by then <see cref="Window.AppWindow"/> is null and the title
    /// bar APIs fail. An exception in one of those handlers ends the app (0xc000027b), so everything
    /// that touches the window checks this first.
    /// </summary>
    public bool IsClosed => _isClosed;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon("Assets/AppIcon.ico");

        _hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        _themeSettings = ThemeSettings.CreateForWindowId(AppWindow.Id);
        _themeSettings.Changed += OnThemeSettingsChanged;
        ConfigureInitialWindowBounds();

        var services = App.CurrentApp.Services;
        _authGateViewModel = services.GetRequiredService<AuthGateViewModel>();
        _shellViewModel = services.GetRequiredService<ShellViewModel>();
        _authSession = services.GetRequiredService<AuthSessionManager>();
        _loginService = services.GetRequiredService<EphemeralWebViewLoginService>();
        _settings = services.GetRequiredService<SettingsStore>();
        _idle = services.GetRequiredService<IdleMemoryController>();

        _authGateViewModel.AuthenticatedReady += OnAuthenticatedReady;
        _shellViewModel.SignedOutRequested += OnSignedOutRequested;
        _authSession.SessionInvalidated += OnSessionInvalidated;
        AppWindow.Closing += AppWindow_Closing;
        AppWindow.Changed += AppWindow_Changed;
        Closed += MainWindow_Closed;
        RootContainer.ActualThemeChanged += (_, _) => UpdateCaptionButtonColors();
        _pendingPlayQuery = App.CurrentApp.InitialPlayQuery;

        ShowAuthGate();
        _ = _authGateViewModel.InitializeAsync();
    }

    /// <summary>Creates the tray icon, thumbnail toolbar and tray lifecycle. Called once the DI graph is ready.</summary>
    public void InitializeShellIntegration()
    {
        if (_shellIntegration is not null)
        {
            return;
        }

        var services = App.CurrentApp.Services;
        _idle.Attach(this, DispatcherQueue);
        try
        {
            _shellIntegration = new WindowsShellIntegration(
                _hwnd,
                DispatcherQueue,
                services.GetRequiredService<IAudioPlaybackEngine>(),
                services.GetRequiredService<IQueueService>(),
                _idle,
                this);
        }
        catch (Exception ex)
        {
            // Tray icon and thumbnail toolbar are optional; without them closing the window quits.
            Boombox.Core.DiagLog.Write("Shell", $"Shell integration unavailable: {ex}");
        }
    }

    public void AttachTitleBar(UIElement titleBar, TitleBarHeightOption heightOption)
    {
        if (_isClosed)
        {
            return;
        }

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
    // ThemeSettings raises Changed off the UI thread (as NowPlayingView and SyncedLyricsControl
    // handle it); RootContainer and the title bar may only be touched on the UI thread.
    private void OnThemeSettingsChanged(ThemeSettings sender, object args)
        => DispatcherQueue.TryEnqueue(UpdateCaptionButtonColors);

    private void UpdateCaptionButtonColors()
    {
        if (_isClosed)
        {
            return;
        }

        var titleBar = AppWindow.TitleBar;
        if (_themeSettings.HighContrast)
        {
            // Contrast themes choose their own caption colours.
            titleBar.ButtonBackgroundColor = null;
            titleBar.ButtonInactiveBackgroundColor = null;
            titleBar.ButtonForegroundColor = null;
            titleBar.ButtonInactiveForegroundColor = null;
            titleBar.ButtonHoverForegroundColor = null;
            titleBar.ButtonHoverBackgroundColor = null;
            titleBar.ButtonPressedForegroundColor = null;
            titleBar.ButtonPressedBackgroundColor = null;
            return;
        }

        // The now-playing view is always dark.
        var isDark = _nowPlayingDragRegion is not null || RootContainer.ActualTheme == ElementTheme.Dark;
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

    // ── Tray lifecycle (ITrayWindowHost) ─────────────────────────────────────────

    void ITrayWindowHost.HideWindow()
    {
        if (!_isClosed)
        {
            AppWindow.Hide();
        }
    }

    void ITrayWindowHost.ShowWindow()
    {
        if (_isClosed)
        {
            return;
        }

        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } overlapped)
        {
            overlapped.Restore();
        }

        AppWindow.Show();
        Activate();
        PInvoke.SetForegroundWindow(new HWND(_hwnd));
    }

    void ITrayWindowHost.UnloadVisualTree()
    {
        // Stage 2: keep only the window, the backdrop and the audio stack.
        if (_shellView is not null)
        {
            UnloadShell();
        }

        if (_miniPlayerView is not null)
        {
            _miniPlayerView.RestoreRequested -= OnMiniPlayerRestoreRequested;
            _miniPlayerView.ReleaseBindings();
            if (ReferenceEquals(RootHost.Content, _miniPlayerView))
            {
                RootHost.Content = null;
            }

            _miniPlayerView = null;
        }
    }

    void ITrayWindowHost.RestoreVisualTree()
    {
        if (!_isSignedIn || _isClosed)
        {
            return;
        }

        if (_isMiniPlayer)
        {
            ShowMiniPlayerContent();
        }
        else
        {
            ShowShell();
        }
    }

    // ── Shell commands (tray / thumbnail toolbar) ───────────────────────────────

    public void ToggleMiniPlayer()
    {
        if (_isMiniPlayer)
        {
            ExitMiniPlayer();
        }
        else
        {
            EnterMiniPlayer();
        }
    }

    public void QuitApplication()
    {
        if (_isClosed)
        {
            return;
        }

        _quitRequested = true;
        PrepareToQuit();
        Close();
    }

    /// <summary>Quits like <see cref="QuitApplication"/> (saving the queue first), then starts again.</summary>
    public void RestartApplication()
    {
        _restartRequested = true;
        QuitApplication();
    }

    /// <summary>Routes a JumpList / command-line target: restore the window, then open the collection.</summary>
    public void HandleJump(JumpTarget target)
    {
        if (_isClosed)
        {
            return;
        }

        _idle.RestoreFromTray();
        if (_isMiniPlayer)
        {
            ExitMiniPlayer();
        }

        if (_shellView is null || !ReferenceEquals(RootHost.Content, _shellView))
        {
            // Not signed in yet (or still on the auth gate): open it once the shell appears.
            _pendingJump = target;
            return;
        }

        OpenJumpTarget(target);
    }

    private void OpenJumpTarget(JumpTarget target)
    {
        if (target.Kind != JumpTargetKind.Playlist)
        {
            return;
        }

        if (string.Equals(target.Id, JumpListArguments.LikedMusicBrowseId, StringComparison.OrdinalIgnoreCase))
        {
            _shellViewModel.NavigateTo("liked");
            return;
        }

        var title = App.CurrentApp.Services.GetRequiredService<JumpListService>().Recent
            .FirstOrDefault(e => string.Equals(e.BrowseId, target.Id, StringComparison.Ordinal))?.Title;
        _shellViewModel.OpenCollection(target.Id, title);
    }

    // ── Now playing ─────────────────────────────────────────────────────────────

    public bool IsFullScreen => !_isClosed && AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    /// <summary>
    /// The now-playing view covers the shell's title bar, so its own empty top area moves the window.
    /// </summary>
    public void AttachNowPlaying(UIElement dragRegion)
    {
        _nowPlayingDragRegion = dragRegion;
        AttachTitleBar(dragRegion, TitleBarHeightOption.Tall);
        UpdateCaptionButtonColors();
    }

    /// <summary>Gives the title bar back to the shell. Ignored if a newer view has taken over.</summary>
    public void DetachNowPlaying(UIElement dragRegion)
    {
        if (!ReferenceEquals(_nowPlayingDragRegion, dragRegion))
        {
            return;
        }

        _nowPlayingDragRegion = null;
        if (RootHost.Content is ShellView shell)
        {
            AttachTitleBar(shell.ViewTitleBar, TitleBarHeightOption.Tall);
        }

        UpdateCaptionButtonColors();
    }

    /// <summary>
    /// Now playing opens in the current window; full screen is optional. Leaving it restores the
    /// window's previous size and position.
    /// </summary>
    public void SetNowPlayingFullScreen(bool fullScreen)
    {
        if (_isMiniPlayer || _isClosed)
        {
            return;
        }

        var kind = AppWindow.Presenter.Kind;
        if (fullScreen && kind == AppWindowPresenterKind.Overlapped)
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }
        else if (!fullScreen && kind == AppWindowPresenterKind.FullScreen)
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            ApplyMinimumSize();
        }
    }

    // ── Mini player (single-window Compact Overlay) ─────────────────────────────

    public void EnterMiniPlayer()
    {
        if (_isMiniPlayer || !_isSignedIn || _isClosed)
        {
            return;
        }

        // Leave full screen first so the saved bounds are the normal window's.
        _shellViewModel.IsNowPlayingExpanded = false;
        SetNowPlayingFullScreen(false);

        if (AppWindow.Presenter is OverlappedPresenter overlapped)
        {
            _overlappedWasMaximized = overlapped.State == OverlappedPresenterState.Maximized;
            if (overlapped.State != OverlappedPresenterState.Restored)
            {
                overlapped.Restore();
            }
        }

        _overlappedBounds = new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        _isMiniPlayer = true;

        // The shell (pages, artwork, panels) is the heavy part; drop it and rebuild it on return.
        if (_shellView is not null)
        {
            UnloadShell();
        }

        ShowMiniPlayerContent();

        var compact = CompactOverlayPresenter.Create();
        compact.InitialSize = CompactOverlaySize.Small;
        AppWindow.SetPresenter(compact);

        var scale = GetScale();
        AppWindow.Resize(new SizeInt32((int)Math.Round(MiniPlayerWidthDip * scale), (int)Math.Round(MiniPlayerHeightDip * scale)));
    }

    public void ExitMiniPlayer()
    {
        if (!_isMiniPlayer || _isClosed)
        {
            return;
        }

        _isMiniPlayer = false;
        AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        ApplyMinimumSize();
        if (_overlappedBounds is { } bounds)
        {
            AppWindow.MoveAndResize(bounds);
        }

        if (_overlappedWasMaximized && AppWindow.Presenter is OverlappedPresenter overlapped)
        {
            overlapped.Maximize();
        }

        if (_miniPlayerView is not null)
        {
            _miniPlayerView.RestoreRequested -= OnMiniPlayerRestoreRequested;
            _miniPlayerView.ReleaseBindings();
            _miniPlayerView = null;
        }

        if (_isSignedIn)
        {
            ShowShell();
        }
        else
        {
            ShowAuthGate();
        }
    }

    private void ShowMiniPlayerContent()
    {
        if (_miniPlayerView is null)
        {
            _miniPlayerView = new MiniPlayerView();
            _miniPlayerView.RestoreRequested += OnMiniPlayerRestoreRequested;
        }

        RootHost.Content = _miniPlayerView;
        AttachTitleBar(_miniPlayerView.TitleBarRegion, TitleBarHeightOption.Standard);
    }

    private void OnMiniPlayerRestoreRequested(object? sender, EventArgs e) => ExitMiniPlayer();

    // ── Content switching ───────────────────────────────────────────────────────

    private void ShowAuthGate()
    {
        _isSignedIn = false;
        if (_isMiniPlayer)
        {
            ExitMiniPlayer();
            return;
        }

        if (_shellView is not null)
        {
            _shellView.Teardown();
            _shellView = null;
        }

        // The torn-down shell no longer reacts to this, so leave full screen here.
        _shellViewModel.IsNowPlayingExpanded = false;
        SetNowPlayingFullScreen(false);

        App.CurrentApp.Services.GetRequiredService<NavigationStateStore>().Clear();
        _authGateView ??= new AuthGateView();
        RootHost.Content = _authGateView;
        AttachTitleBar(_authGateView.ViewTitleBar, TitleBarHeightOption.Standard);
    }

    private void ShowShell()
    {
        _isSignedIn = true;
        if (_isMiniPlayer)
        {
            ShowMiniPlayerContent();
            return;
        }

        _shellViewModel.RefreshAccountSummary();
        _shellView ??= new ShellView();

        // Signed in: the gate is built again if the user signs out. Every launch shows it first, so
        // its TitleBar was in the window; drop the icon while it still is, or the released TitleBar
        // leaves a handler on the window that crashes the next title-bar touch or drag
        // (see TitleBarIcon).
        _authGateView?.ReleaseTitleBar();
        RootHost.Content = _shellView;
        _authGateView = null;

        if (!s_perfShellLogged && Boombox.Core.PerfLog.IsEnabled)
        {
            s_perfShellLogged = true;
            Boombox.Core.PerfLog.Write("Start", $"shell shown +{Boombox.Core.PerfLog.SinceProcessStart()}ms since process start");
        }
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

        if (_pendingJump is { } jump)
        {
            _pendingJump = null;
            OpenJumpTarget(jump);
        }
    }

    private void UnloadShell()
    {
        if (_shellView is null)
        {
            return;
        }

        _shellView.CaptureNavigationState();
        _shellView.Teardown();
        if (ReferenceEquals(RootHost.Content, _shellView))
        {
            RootHost.Content = null;
        }

        // The window keeps a reference to its title bar element; while the shell's (or the
        // now-playing view's) is set, the whole shell stays alive after the unload.
        SetTitleBar(null);
        _shellView = null;
        if (_nowPlayingDragRegion is not null)
        {
            _nowPlayingDragRegion = null;
            UpdateCaptionButtonColors();
        }
    }

    private void OnAuthenticatedReady(object? sender, EventArgs e)
    {
        App.CurrentApp.Services.GetRequiredService<IOfflineSyncService>().Start();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed)
            {
                return;
            }

            if (_idle.IsStage2Unloaded)
            {
                // Signed in while unloaded in the tray (startup launch): build on restore.
                _isSignedIn = true;
                return;
            }

            ShowShell();
        });
    }

    private void OnSignedOutRequested(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed)
            {
                return;
            }

            ShowAuthGate();
            _ = _authGateViewModel.InitializeAsync(forceReset: true);
        });
    }

    private void OnSessionInvalidated(object? sender, EventArgs e)
    {
        // Raised by sign-out too.
        App.CurrentApp.Services.GetRequiredService<IOfflineSyncService>().Stop();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isClosed && RootHost.Content is not AuthGateView)
            {
                ShowAuthGate();
                _ = _authGateViewModel.InitializeAsync(forceReset: true);
            }
        });
    }

    // ── Close / quit ────────────────────────────────────────────────────────────

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!WindowLifecyclePolicy.ShouldHideToTrayOnClose(
                _quitRequested,
                hasTrayIcon: _shellIntegration is not null,
                _isSignedIn,
                _settings.Current.MinimizeToTrayOnClose))
        {
            // Signed out there is nothing to keep running: X quits, sign-in window included.
            PrepareToQuit();
            return;
        }

        // X keeps boombox playing in the tray (Stage 1); "완전 종료" in the tray menu really quits.
        args.Cancel = true;
        _idle.EnterTrayStage1();
    }

    /// <summary>
    /// Runs before the window closes for good. Closes the sign-in window first (it is owned by this
    /// one; destroyed along with it, WinUI would still count it as open and the process would stay
    /// alive without a window), and stops taking activations from new launches, which then start
    /// a fresh instance instead of being routed into this closing one.
    /// </summary>
    private void PrepareToQuit()
    {
        if (_quitPrepared)
        {
            return;
        }

        _quitPrepared = true;
        try
        {
            _loginService.Shutdown();
        }
        catch (Exception ex)
        {
            Boombox.Core.DiagLog.Write("App", $"Closing the sign-in window failed: {ex}");
        }

        App.CurrentApp.BeginShutdown();
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        // First: the content is unloaded after this, and its handlers must leave the window alone.
        _isClosed = true;
        PrepareToQuit();
        _authGateViewModel.AuthenticatedReady -= OnAuthenticatedReady;
        _shellViewModel.SignedOutRequested -= OnSignedOutRequested;
        _authSession.SessionInvalidated -= OnSessionInvalidated;
        AppWindow.Closing -= AppWindow_Closing;
        AppWindow.Changed -= AppWindow_Changed;
        _themeSettings.Changed -= OnThemeSettingsChanged;

        _shellIntegration?.Dispose();
        _shellIntegration = null;
        _idle.Dispose();
        TrackToastNotificationService.Shutdown();

        // Saves the queue (only once it was restored) and disposes the remaining singletons:
        // media player, open stream caches, SMTC, telemetry, HTTP clients.
        App.CurrentApp.ShutdownServices();

        if (_restartRequested)
        {
            // Ends this process on success. If it fails, the app just stays closed.
            var failure = Microsoft.Windows.AppLifecycle.AppInstance.Restart(string.Empty);
            Boombox.Core.DiagLog.Write("App", $"Restart failed: {failure}");
        }

        // End the UI thread even if some other window is still counted as open.
        Application.Current.Exit();
    }

    /// <summary>
    /// DPI of the monitor the window is on right now. XamlRoot.RasterizationScale lags behind
    /// AppWindow moves, so read the HWND's DPI directly before converting DIPs to physical pixels.
    /// </summary>
    private double GetScale()
    {
        var dpi = PInvoke.GetDpiForWindow(new HWND(_hwnd));
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    private void ConfigureInitialWindowBounds()
    {
        var scale = PInvoke.GetDpiForWindow(new HWND(_hwnd)) / 96.0;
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
        }
        else
        {
            AppWindow.Resize(new SizeInt32(targetW, targetH));
        }

        ApplyMinimumSize();
    }

    /// <summary>
    /// Keeps the window large enough for the sign-in button and the shell. The presenter takes
    /// physical pixels, so this runs again when the window moves to a monitor with another scale
    /// and whenever the overlapped presenter is set again.
    /// </summary>
    private void ApplyMinimumSize()
    {
        if (_isClosed || AppWindow.Presenter is not OverlappedPresenter overlapped)
        {
            return;
        }

        var scale = GetScale();
        var (width, height) = WindowLifecyclePolicy.GetMinimumWindowSize(scale);
        if (DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest) is { } display)
        {
            // Never more than the screen (a small screen at a large scale).
            width = Math.Min(width, display.WorkArea.Width);
            height = Math.Min(height, display.WorkArea.Height);
        }

        overlapped.PreferredMinimumWidth = width;
        overlapped.PreferredMinimumHeight = height;
        _minimumSizeScale = scale;
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if ((args.DidPositionChange || args.DidSizeChange) && !_isClosed && GetScale() != _minimumSizeScale)
        {
            ApplyMinimumSize();
        }
    }
}
