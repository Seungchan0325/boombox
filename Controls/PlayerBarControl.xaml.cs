using Boombox.Core;
using Boombox.ViewModels;
using Boombox.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace Boombox.Controls;

public sealed partial class PlayerBarControl : UserControl
{
    public PlayerBarViewModel ViewModel { get; }
    public ShellViewModel Shell { get; }

    public PlayerBarControl()
    {
        var services = App.CurrentApp.Services;
        ViewModel = services.GetRequiredService<PlayerBarViewModel>();
        Shell = services.GetRequiredService<ShellViewModel>();

        InitializeComponent();

        SeekSlider.AddHandler(PointerPressedEvent, new PointerEventHandler(SeekSlider_PointerPressed), handledEventsToo: true);
        SeekSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(SeekSlider_PointerReleased), handledEventsToo: true);
        SeekSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(SeekSlider_PointerCaptureLost), handledEventsToo: true);
    }

    // Below these dock widths the right-hand group no longer fits next to the transport
    // controls: drop the mini-player button first (it moves to the "더보기" menu), then the
    // time text (the seek bar still shows progress), then some of the spacing. That keeps the
    // button that opens now playing, at the far right, from being cut off.
    private const double HideMiniPlayerButtonBelow = 900;
    private const double HideTimeTextBelow = 800;
    private const double TightSpacingBelow = 720;

    private void DockContentGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        MiniPlayerButton.Visibility = width < HideMiniPlayerButtonBelow ? Visibility.Collapsed : Visibility.Visible;
        TimeTextPanel.Visibility = width < HideTimeTextBelow ? Visibility.Collapsed : Visibility.Visible;
        DockContentGrid.ColumnSpacing = width < TightSpacingBelow ? 8 : 20;
        TransportPanel.Spacing = width < TightSpacingBelow ? 2 : 12;
    }

    /// <summary>Where the now-playing view grows from and shrinks back to, relative to <paramref name="view"/>.</summary>
    public NowPlayingOrigin GetNowPlayingOrigin(UIElement view) => new(
        GetBounds(Dock, view),
        (float)Dock.CornerRadius.TopLeft,
        GetBounds(Artwork, view),
        Artwork.CurrentImage);

    /// <summary>Puts focus where it was before the now-playing view opened.</summary>
    public void FocusExpandButton() => ExpandButton.Focus(FocusState.Programmatic);

    private static Rect GetBounds(FrameworkElement element, UIElement relativeTo)
        => element.TransformToVisual(relativeTo).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    /// <summary>Disconnects x:Bind from the singleton view models so the shell can be collected after a tray unload.</summary>
    public void ReleaseBindings() => Bindings.StopTracking();

    private void TrackMenuButton_Click(object sender, RoutedEventArgs e)
    {
        var track = App.CurrentApp.Services.GetRequiredService<Boombox.Core.Abstractions.IQueueService>().CurrentTrack;
        if (track is null)
        {
            return;
        }

        var flyout = Boombox.Views.Helpers.TrackContextMenuBuilder.Build(new TrackItemViewModel(track, isPlaying: true), XamlRoot);
        flyout.Items.Add(new MenuFlyoutSeparator());
        var stats = new MenuFlyoutItem { Text = Loc.Get("Stats_Title"), Icon = new FontIcon { Glyph = "\uE9D9" } };
        stats.Click += async (_, _) => await ShowStatsForNerdsAsync();
        flyout.Items.Add(stats);

        // No room for its button in a narrow window.
        if (MiniPlayerButton.Visibility == Visibility.Collapsed)
        {
            var mini = new MenuFlyoutItem
            {
                Text = AutomationProperties.GetName(MiniPlayerButton),
                Icon = new FontIcon { Glyph = "\uEE49" }
            };
            mini.Click += MiniPlayerButton_Click;
            flyout.Items.Add(mini);
        }

        flyout.ShowAt(TrackMenuButton);
    }

    /// <summary>"전문 통계": what the engine is actually playing.</summary>
    private async Task ShowStatsForNerdsAsync()
    {
        var engine = App.CurrentApp.Services.GetRequiredService<Boombox.Playback.AudioPlaybackEngine>();
        var stream = engine.CurrentResolvedStream;
        if (XamlRoot is null)
        {
            return;
        }

        var lines = stream is null
            ? Loc.Get("Stats_NoStream")
            : string.Join(
                Environment.NewLine,
                Loc.Format("Stats_VideoIdFormat", stream.VideoId),
                $"itag: {stream.Itag}",
                Loc.Format("Stats_FormatFormat", stream.MimeType),
                Loc.Format("Stats_BitrateFormat", stream.BitrateBps is { } bps ? $"{bps / 1000} kbps" : Loc.Get("Stats_Unknown")),
                Loc.Format("Stats_SizeFormat", stream.ContentLength > 0 ? $"{stream.ContentLength / 1024.0 / 1024.0:F2} MB" : Loc.Get("Stats_Unknown")),
                Loc.Format("Stats_LoudnessFormat", stream.LoudnessDb is { } db ? $"{db:F1} dB" : Loc.Get("Stats_NotAvailable")),
                Loc.Format("Stats_SourceFormat", stream.Source is Boombox.Core.Models.LocalFileStreamSource file
                    ? Loc.Get(file.IsOffline ? "Stats_SourceOffline" : "Stats_SourceCache")
                    : stream.Source.GetType().Name.Replace("StreamSource", string.Empty, StringComparison.Ordinal)),
                Loc.Format("Stats_ExpiryFormat", stream.Source is Boombox.Core.Models.LocalFileStreamSource
                    ? Loc.Get("Stats_ExpiryLocal")
                    : $"{stream.ExpiresAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}"));

        var dialog = new ContentDialog
        {
            Title = Loc.Get("Stats_Title"),
            Content = new TextBlock { Text = lines, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = Loc.Get("Common_Close"),
            DefaultButton = ContentDialogButton.Close
        };
        await Boombox.Views.Helpers.DialogHost.ShowAsync(dialog, XamlRoot);
    }

    private void MiniPlayerButton_Click(object sender, RoutedEventArgs e)
        => App.CurrentApp.MainWindow?.EnterMiniPlayer();

    /// <summary>MenuFlyout has no ItemsSource, so rows are built here; selection goes through the view model's command.</summary>
    private void OutputDeviceFlyout_Opening(object sender, object e)
    {
        OutputDeviceFlyout.Items.Clear();
        var options = ViewModel.GetOutputDeviceOptions();
        for (var i = 0; i < options.Count; i++)
        {
            var option = options[i];
            var item = new RadioMenuFlyoutItem
            {
                Text = option.DisplayName,
                GroupName = "boombox-output",
                IsChecked = option.IsSelected,
                Command = ViewModel.SelectOutputDeviceCommand,
                CommandParameter = option.DeviceId
            };
            AutomationProperties.SetAutomationId(item, i == 0 ? "OutputDeviceDefaultItem" : $"OutputDeviceItem{i}");
            OutputDeviceFlyout.Items.Add(item);

            if (i == 0 && options.Count > 1)
            {
                OutputDeviceFlyout.Items.Add(new MenuFlyoutSeparator());
            }
        }
    }

    private void SeekSlider_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        ViewModel.BeginScrub();
    }

    private void SeekSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        ViewModel.PreviewScrub(e.NewValue);
    }

    private async void SeekSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        await ViewModel.CommitScrubAsync(SeekSlider.Value);
    }

    private async void SeekSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        await ViewModel.CommitScrubAsync(SeekSlider.Value);
    }

    private async void SeekSlider_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down
            or VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Home or VirtualKey.End)
        {
            await ViewModel.SeekToSecondsAsync(SeekSlider.Value);
        }
    }

    private void VolumeControl_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        ViewModel.AdjustVolumeByDelta(delta > 0 ? 5.0 : -5.0);
        e.Handled = true;
    }
}
