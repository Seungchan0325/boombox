using System.ComponentModel;
using System.Numerics;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.ViewManagement;

namespace Boombox.Views;

/// <summary>
/// Now playing: cover, track and synced lyrics over a backdrop made from the cover. Fills the
/// window, and optionally the whole screen. Created when it opens and discarded when it closes.
/// </summary>
public sealed partial class NowPlayingView : UserControl
{
    // In a smaller window the lyrics get all the room: the track moves to the top bar and its
    // actions to the bottom.
    private const double CompactWidth = 760;
    private const double WideWidth = 1200;

    // Too narrow for the volume or shuffle / repeat next to the main buttons.
    private const double HideVolumeBelow = 600;
    private const double TightTransportBelow = 480;
    private const double MinArtwork = 160;
    private const double MaxArtwork = 600;

    // Room the title and its spacing need below the cover.
    private const double TrackInfoHeight = 124;
    private const float PausedScale = 0.9f;

    private readonly bool _isHighContrast = new AccessibilitySettings().HighContrast;
    private string? _backdropUrl;
    private bool _isAttached;
    private MainWindow? _window;
    private readonly TitleBarClickAreas _clickAreas;

    public NowPlayingView()
    {
        var services = App.CurrentApp.Services;
        Player = services.GetRequiredService<PlayerBarViewModel>();
        Shell = services.GetRequiredService<ShellViewModel>();
        InitializeComponent();
        _clickAreas = new TitleBarClickAreas(this, () => new FrameworkElement[] { CloseButton, ViewButtons });

        // Same as the player bar: the slider marks these events as handled.
        SeekSlider.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => Player.BeginScrub()), handledEventsToo: true);
        SeekSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(SeekSlider_PointerEnded), handledEventsToo: true);
        SeekSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(SeekSlider_PointerEnded), handledEventsToo: true);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public PlayerBarViewModel Player { get; }
    public ShellViewModel Shell { get; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isAttached)
        {
            return;
        }

        _isAttached = true;
        Player.PropertyChanged += OnPlayerPropertyChanged;
        _window = App.CurrentApp.MainWindow;
        if (_window is not null)
        {
            _window.AppWindow.Changed += OnAppWindowChanged;
            _window.AttachNowPlaying(DragRegion);
            _clickAreas.Start(_window.AppWindow.Id);
        }

        XamlRoot.Changed += OnXamlRootChanged;
        UpdateWindowMode();
        UpdateArtworkScale();
        _ = UpdateBackdropAsync();

        // Focus inside the view keeps Tab off the hidden page (and Esc closes it).
        CloseButton.Focus(FocusState.Programmatic);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isAttached = false;
        Player.PropertyChanged -= OnPlayerPropertyChanged;
        if (XamlRoot is { } xamlRoot)
        {
            xamlRoot.Changed -= OnXamlRootChanged;
        }

        if (_window is { } window)
        {
            _window = null;
            window.AppWindow.Changed -= OnAppWindowChanged;
            _clickAreas.Stop();
            window.DetachNowPlaying(DragRegion);
        }

        // The view models outlive this view.
        Bindings.StopTracking();
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerBarViewModel.ArtworkUrl):
                _ = UpdateBackdropAsync();
                break;

            case nameof(PlayerBarViewModel.IsPlaying):
            case nameof(PlayerBarViewModel.IsBuffering):
                UpdateArtworkScale();
                break;
        }
    }

    private async Task UpdateBackdropAsync()
    {
        var url = Player.ArtworkUrl;

        // High contrast keeps its plain background.
        if (_isHighContrast || string.Equals(url, _backdropUrl, StringComparison.Ordinal))
        {
            return;
        }

        _backdropUrl = url;
        var bitmap = string.IsNullOrWhiteSpace(url) ? null : await ArtworkBackdrop.CreateAsync(url);
        if (!_isAttached || !string.Equals(url, _backdropUrl, StringComparison.Ordinal))
        {
            return; // Closed, or another track started meanwhile.
        }

        var (next, previous) = BackdropA.Opacity > 0 ? (BackdropB, BackdropA) : (BackdropA, BackdropB);
        previous.Opacity = 0;
        if (bitmap is not null)
        {
            next.Source = bitmap;
            next.Opacity = 1;
        }
    }

    private void UpdateArtworkScale()
    {
        var size = (float)ArtworkHost.ActualWidth;
        ArtworkHost.CenterPoint = new Vector3(size / 2, size / 2, 0);
        ArtworkHost.Scale = Player.IsPlaying || Player.IsBuffering ? Vector3.One : new Vector3(PausedScale, PausedScale, 1);
    }

    // ── Window ──────────────────────────────────────────────────────────────────

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange || args.DidSizeChange)
        {
            UpdateWindowMode();
        }
    }

    // The width of the window buttons in DIPs depends on the scaling.
    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateWindowMode();

    private void UpdateWindowMode()
    {
        if (_window is not { } window || XamlRoot is null)
        {
            return;
        }

        var isFullScreen = window.IsFullScreen;
        var windowButtons = isFullScreen ? 0 : window.AppWindow.TitleBar.RightInset / XamlRoot.RasterizationScale;

        // In a window the bar lines up with the window buttons; full screen has none.
        TopBar.Margin = new Thickness(
            0,
            isFullScreen ? 16 : 0,
            Math.Max(0, windowButtons + 8 - LayoutGrid.Padding.Right),
            0);

        var label = Loc.Get(isFullScreen ? "NowPlaying_ExitFullScreen" : "NowPlaying_EnterFullScreen");
        FullScreenIcon.Glyph = isFullScreen ? "\uE73F" : "\uE740";
        AutomationProperties.SetName(FullScreenButton, label);
        ToolTipService.SetToolTip(FullScreenButton, label);
    }

    private void FullScreenButton_Click(object sender, RoutedEventArgs e)
        => _window?.SetNowPlayingFullScreen(!_window.IsFullScreen);

    // ── Layout ──────────────────────────────────────────────────────────────────

    private void View_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var side = width >= WideWidth ? 32 : 16;
        LayoutGrid.Padding = new Thickness(side, 0, side, e.NewSize.Height >= 600 ? 28 : 12);

        var inner = new Thickness(width >= WideWidth ? 48 : 8, 0, width >= WideWidth ? 48 : 8, 0);
        StageGrid.Padding = inner;
        ControlsGrid.Padding = inner;
        TrackPanel.Margin = new Thickness(0, 0, width >= WideWidth ? 72 : 32, 0);

        VolumePanel.Visibility = width < HideVolumeBelow ? Visibility.Collapsed : Visibility.Visible;
        TransportPanel.Spacing = width < TightTransportBelow ? 2 : 16;
        UpdateWindowMode();
    }

    private void StageGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var isCompact = width < CompactWidth || e.NewSize.Height < MinArtwork + TrackInfoHeight;
        TrackPanel.Visibility = isCompact ? Visibility.Collapsed : Visibility.Visible;
        CompactHeader.Visibility = isCompact ? Visibility.Visible : Visibility.Collapsed;
        CompactActions.Visibility = CompactHeader.Visibility;

        var size = Math.Floor(Math.Clamp(
            Math.Min(width * 0.36, e.NewSize.Height - TrackInfoHeight),
            MinArtwork,
            MaxArtwork));
        TrackPanel.Width = size;
        ArtworkHost.Width = ArtworkHost.Height = size;
        ArtworkHost.CenterPoint = new Vector3((float)size / 2, (float)size / 2, 0);
    }

    private void QueueButton_Click(object sender, RoutedEventArgs e)
    {
        Shell.IsNowPlayingExpanded = false;
        Shell.RightPanelTab = "queue";
        Shell.IsRightPanelOpen = true;
    }

    private void MiniPlayerButton_Click(object sender, RoutedEventArgs e)
        => App.CurrentApp.MainWindow?.EnterMiniPlayer();

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement button &&
            App.CurrentApp.Services.GetRequiredService<IQueueService>().CurrentTrack is { } track)
        {
            TrackContextMenuBuilder
                .Build(new TrackItemViewModel(track, isPlaying: true), XamlRoot)
                .ShowAt(button, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedRight });
        }
    }

    private void SeekSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        => Player.PreviewScrub(e.NewValue);

    private async void SeekSlider_PointerEnded(object sender, PointerRoutedEventArgs e)
        => await Player.CommitScrubAsync(SeekSlider.Value);

    private async void SeekSlider_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down
            or VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Home or VirtualKey.End)
        {
            await Player.SeekToSecondsAsync(SeekSlider.Value);
        }
    }

    private void VolumePanel_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta != 0)
        {
            Player.AdjustVolumeByDelta(delta > 0 ? 5 : -5);
            e.Handled = true;
        }
    }
}
