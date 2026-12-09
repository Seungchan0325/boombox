using System.Windows.Input;
using Boombox.Core;
using Boombox.Core.Models;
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
using Windows.UI.ViewManagement;

namespace Boombox.Controls;

public sealed partial class PlayerBarControl : UserControl
{
    private readonly UISettings _uiSettings = new();
    private PlayerBarStep _layoutStep;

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
        SeekSlider.AddHandler(KeyDownEvent, new KeyEventHandler(SeekSlider_KeyDown), handledEventsToo: true);
        _externalSeek = new ExternalSeekDetector(SeekSlider, ViewModel);
        SeekSlider.LostFocus += (_, _) => _externalSeek!.IsKeyHeld = false; // A key up that went elsewhere.

        // The data saver indicator changes the width budget; the singleton view model must not keep this alive.
        Loaded += (_, _) => ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        Unloaded += (_, _) => ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerBarViewModel.IsDataSaverActive))
        {
            UpdateLayoutStep();
        }
    }

    private void DataSaverSettingsLink_Click(object sender, RoutedEventArgs e)
    {
        DataSaverFlyout.Hide();
        Shell.OpenSettingsCommand.Execute(null);
    }

    private readonly ExternalSeekDetector? _externalSeek; // Null while InitializeComponent sets the slider up.

    /// <summary>
    /// Hides what no longer fits (see <see cref="PlayerBarStep"/>). The buttons move to the "더보기"
    /// menu; the time text doesn't, as the seek bar still shows progress. Play/pause, previous,
    /// next, volume and the button that opens now playing, at the far right, always stay.
    /// </summary>
    /// <remarks>Also called when the time text's size changes, which the Windows text size does.</remarks>
    private void DockLayout_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateLayoutStep();

    private void UpdateLayoutStep()
    {
        var width = DockRoot.ActualWidth;
        var step = PlayerBarLayout.GetStep(width, _uiSettings.TextScaleFactor, ViewModel.IsDataSaverActive);
        _layoutStep = step;

        HideFrom(PlayerBarStep.NoMiniPlayer, MiniPlayerButton);
        HideFrom(PlayerBarStep.NoTimeText, TimeTextPanel);
        DataSaverHost.Visibility = step < PlayerBarStep.NoTimeText && ViewModel.IsDataSaverActive
            ? Visibility.Visible
            : Visibility.Collapsed;
        HideFrom(PlayerBarStep.NoOutputDevice, OutputDeviceButton);
        HideFrom(PlayerBarStep.NoDislike, DislikeButton);
        HideFrom(PlayerBarStep.NoShuffleAndRepeat, ShuffleHost);
        HideFrom(PlayerBarStep.NoShuffleAndRepeat, RepeatHost);
        HideFrom(PlayerBarStep.NoLyrics, LyricsHost);
        HideFrom(PlayerBarStep.NoQueue, QueueHost);
        HideFrom(PlayerBarStep.NoLike, LikeButton);

        DockContentGrid.ColumnSpacing = PlayerBarLayout.GetColumnSpacing(step);
        TransportPanel.Spacing = PlayerBarLayout.GetTransportSpacing(step);
        TrackButtonsPanel.Spacing = PlayerBarLayout.GetTrackButtonSpacing(step);
        RightColumn.MinWidth = PlayerBarLayout.GetRightColumnMinWidth(width, step);

        void HideFrom(PlayerBarStep first, UIElement element)
            => element.Visibility = step >= first ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// Without a track the menu only has the hidden controls. The mini player button is the first to be hidden.
    /// </summary>
    private bool IsTrackMenuEnabled(bool hasTrack, Visibility miniPlayerButton)
        => hasTrack || miniPlayerButton == Visibility.Collapsed;

    /// <summary>Where the now-playing view grows from and shrinks back to, relative to <paramref name="view"/>.</summary>
    public NowPlayingOrigin GetNowPlayingOrigin(UIElement view) => new(
        GetBounds(Dock, view),
        (float)Dock.CornerRadius.TopLeft,
        GetBounds(Artwork, view),
        Artwork.CurrentImage);

    /// <summary>Puts focus where it was before the now-playing view opened.</summary>
    public void FocusExpandButton() => ExpandButton.Focus(FocusState.Programmatic);

    /// <summary>
    /// Empty when the two aren't in the same live tree (the shell is being unloaded for the tray or the
    /// mini player while the view opens or closes): TransformToVisual throws then, and from a Loaded or
    /// animation callback that would end the app. The transition then just has no origin to grow from.
    /// </summary>
    private static Rect GetBounds(FrameworkElement element, UIElement relativeTo)
    {
        try
        {
            return element.XamlRoot is not null
                ? element.TransformToVisual(relativeTo).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight))
                : Rect.Empty;
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException)
        {
            Boombox.Core.DiagLog.Write("NowPlaying", $"Player bar bounds unavailable: {ex.Message}");
            return Rect.Empty;
        }
    }

    /// <summary>Disconnects x:Bind from the singleton view models so the shell can be collected after a tray unload.</summary>
    public void ReleaseBindings() => Bindings.StopTracking();

    private void TrackMenuButton_Click(object sender, RoutedEventArgs e)
    {
        var track = App.CurrentApp.Services.GetRequiredService<Boombox.Core.Abstractions.IQueueService>().CurrentTrack;
        var flyout = new MenuFlyout();
        if (track is not null)
        {
            flyout = Boombox.Views.Helpers.TrackContextMenuBuilder.Build(new TrackItemViewModel(track, isPlaying: true), XamlRoot);
            ReplaceHiddenRatings(flyout.Items);
            flyout.Items.Add(new MenuFlyoutSeparator());
            var stats = new MenuFlyoutItem { Text = Loc.Get("Stats_Title"), Icon = new FontIcon { Glyph = "\uE9D9" } };
            stats.Click += async (_, _) => await ShowStatsForNerdsAsync();
            flyout.Items.Add(stats);
        }

        var trackItems = flyout.Items.Count;
        AddHiddenControls(flyout.Items);
        if (trackItems > 0 && flyout.Items.Count > trackItems)
        {
            flyout.Items.Insert(trackItems, new MenuFlyoutSeparator());
        }
        if (flyout.Items.Count > 0)
        {
            flyout.ShowAt(TrackMenuButton);
        }
    }

    /// <summary>
    /// The track menu has its own like and dislike. While the bar's buttons are hidden, toggles
    /// with the buttons' state and commands replace them, so neither is listed twice.
    /// </summary>
    private void ReplaceHiddenRatings(IList<MenuFlyoutItemBase> items)
    {
        if (_layoutStep >= PlayerBarStep.NoLike)
        {
            Replace(
                CreateToggle("PlayerMenuLikeItem", Loc.Get("Player_Like"), "\uEB51", ViewModel.IsCurrentTrackLiked, ViewModel.ToggleLikeCommand),
                Loc.Get("Player_AddLike"),
                Loc.Get("Player_Unlike"));
        }

        if (_layoutStep >= PlayerBarStep.NoDislike)
        {
            Replace(
                CreateToggle("PlayerMenuDislikeItem", AutomationProperties.GetName(DislikeButton), "\uE8E0", ViewModel.IsCurrentTrackDisliked, ViewModel.ToggleDislikeCommand),
                Loc.Get("Player_Dislike"),
                Loc.Get("Player_RemoveDislike"));
        }

        void Replace(MenuFlyoutItem toggle, string offText, string onText)
        {
            var existing = items.FirstOrDefault(i => i is MenuFlyoutItem item && (item.Text == offText || item.Text == onText));
            if (existing is not null)
            {
                items[items.IndexOf(existing)] = toggle;
            }
            else
            {
                items.Add(toggle);
            }
        }
    }

    /// <summary>The controls with no room in a narrow window that also work without a track.</summary>
    private void AddHiddenControls(IList<MenuFlyoutItemBase> items)
    {
        if (_layoutStep >= PlayerBarStep.NoTimeText && ViewModel.IsDataSaverActive)
        {
            var dataSaver = new MenuFlyoutItem
            {
                Text = Loc.Get("PlayerMenu_DataSaverActive"),
                Icon = new FontIcon { Glyph = "\uE8BE" }
            };
            AutomationProperties.SetAutomationId(dataSaver, "PlayerMenuDataSaverItem");
            dataSaver.Click += (_, _) => Shell.OpenSettingsCommand.Execute(null);
            items.Add(dataSaver);
        }

        if (_layoutStep >= PlayerBarStep.NoShuffleAndRepeat)
        {
            items.Add(CreateToggle("PlayerMenuShuffleItem", Loc.Get("Player_Shuffle"), "\uE8B1", ViewModel.IsShuffleEnabled, ViewModel.ToggleShuffleCommand));

            var repeat = new MenuFlyoutSubItem
            {
                Text = Loc.Get("Player_Repeat"),
                Icon = new FontIcon { Glyph = UiFormat.RepeatGlyph(ViewModel.RepeatMode) }
            };
            AutomationProperties.SetAutomationId(repeat, "PlayerMenuRepeatItem");
            AddRepeatMode(repeat.Items, RepeatMode.Off, Loc.Get("Player_RepeatModeOff"));
            AddRepeatMode(repeat.Items, RepeatMode.All, Loc.Get("Player_RepeatModeAll"));
            AddRepeatMode(repeat.Items, RepeatMode.One, Loc.Get("Player_RepeatModeOne"));
            items.Add(repeat);
        }

        if (_layoutStep >= PlayerBarStep.NoLyrics)
        {
            items.Add(CreateToggle("PlayerMenuLyricsItem", AutomationProperties.GetName(LyricsToggleButton), "\uE90B", Shell.IsLyricsPanelActive, Shell.ToggleRightPanelCommand, "lyrics"));
        }

        if (_layoutStep >= PlayerBarStep.NoQueue)
        {
            items.Add(CreateToggle("PlayerMenuQueueItem", AutomationProperties.GetName(QueueToggleButton), "\uEA37", Shell.IsQueuePanelActive, Shell.ToggleRightPanelCommand, "queue"));
        }

        if (_layoutStep >= PlayerBarStep.NoOutputDevice)
        {
            var output = new MenuFlyoutSubItem
            {
                Text = AutomationProperties.GetName(OutputDeviceButton),
                Icon = new FontIcon { Glyph = "\uE7F5" }
            };
            AutomationProperties.SetAutomationId(output, "PlayerMenuOutputDeviceItem");
            AddOutputDevices(output.Items);
            items.Add(output);
        }

        if (_layoutStep >= PlayerBarStep.NoMiniPlayer)
        {
            var mini = new MenuFlyoutItem
            {
                Text = AutomationProperties.GetName(MiniPlayerButton),
                Icon = new FontIcon { Glyph = "\uEE49" }
            };
            AutomationProperties.SetAutomationId(mini, "PlayerMenuMiniPlayerItem");
            mini.Click += MiniPlayerButton_Click;
            items.Add(mini);
        }
    }

    private void AddRepeatMode(IList<MenuFlyoutItemBase> items, RepeatMode mode, string text)
    {
        var item = new RadioMenuFlyoutItem
        {
            Text = text,
            GroupName = "boombox-repeat",
            IsChecked = ViewModel.RepeatMode == mode
        };
        AutomationProperties.SetAutomationId(item, $"PlayerMenuRepeat{mode}Item");
        item.Click += async (_, _) => await ViewModel.SetRepeatModeAsync(mode);
        items.Add(item);
    }

    private static ToggleMenuFlyoutItem CreateToggle(
        string automationId,
        string text,
        string glyph,
        bool isChecked,
        ICommand command,
        string? parameter = null)
    {
        var item = new ToggleMenuFlyoutItem
        {
            Text = text,
            Icon = new FontIcon { Glyph = glyph },
            IsChecked = isChecked,
            CommandParameter = parameter,
            Command = command
        };
        AutomationProperties.SetAutomationId(item, automationId);
        return item;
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
                Loc.Format("Stats_LoudnessFormat", DescribeNormalization(
                    stream.LoudnessDb ?? engine.CurrentSnapshot.CurrentTrack?.LoudnessDb,
                    engine.EnableLoudnessNormalization)),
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

    /// <summary>Whether normalization is on and what it does to this track, not just the track's loudness.</summary>
    private static string DescribeNormalization(double? loudnessDb, bool enabled)
    {
        var trackDb = loudnessDb is { } db && double.IsFinite(db) ? $"{db:+0.0;-0.0;0.0} dB" : Loc.Get("Stats_NotAvailable");
        var (state, appliedDb) = Boombox.Playback.VolumeNormalizationPolicy.Describe(loudnessDb, enabled);
        return state switch
        {
            Boombox.Playback.NormalizationState.Off => Loc.Format("Stats_NormalizationOffFormat", trackDb),
            Boombox.Playback.NormalizationState.NoLoudnessData => Loc.Get("Stats_NormalizationNoData"),
            Boombox.Playback.NormalizationState.NotNeeded => Loc.Format("Stats_NormalizationNotNeededFormat", trackDb),
            _ => Loc.Format("Stats_NormalizationAppliedFormat", $"{appliedDb:0.0} dB", trackDb)
        };
    }

    private void MiniPlayerButton_Click(object sender, RoutedEventArgs e)
        => App.CurrentApp.MainWindow?.EnterMiniPlayer();

    /// <summary>MenuFlyout has no ItemsSource, so rows are built here; selection goes through the view model's command.</summary>
    private void OutputDeviceFlyout_Opening(object sender, object e)
    {
        OutputDeviceFlyout.Items.Clear();
        AddOutputDevices(OutputDeviceFlyout.Items);
    }

    private void AddOutputDevices(IList<MenuFlyoutItemBase> items)
    {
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
            items.Add(item);

            if (i == 0 && options.Count > 1)
            {
                items.Add(new MenuFlyoutSeparator());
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

        // A value set through UI Automation (RangeValue.SetValue) comes with no pointer or key
        // input, so nothing else would seek.
        _externalSeek?.OnValueChanged(e.NewValue);
    }

    private void SeekSlider_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (IsSeekKey(e.Key))
        {
            _externalSeek!.IsKeyHeld = true;
        }
    }

    internal static bool IsSeekKey(VirtualKey key)
        => key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down
            or VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Home or VirtualKey.End;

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
        if (IsSeekKey(e.Key))
        {
            _externalSeek!.IsKeyHeld = false;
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
