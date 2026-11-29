using Boombox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Boombox.Controls;

/// <summary>
/// Shows <see cref="LyricsViewModel"/>: follows the sung line (unless the user is scrolling) and seeks
/// when a line is clicked. Attaches to the view model only while loaded, so lyrics are fetched and
/// the follow timer runs only when this panel can be seen.
/// </summary>
public sealed partial class LyricsPanelControl : UserControl
{
    /// <summary>After a manual scroll, wait this long before following the sung line again.</summary>
    private static readonly TimeSpan ManualScrollGrace = TimeSpan.FromSeconds(4);

    public static readonly DependencyProperty IsLargeProperty = DependencyProperty.Register(
        nameof(IsLarge),
        typeof(bool),
        typeof(LyricsPanelControl),
        new PropertyMetadata(false, OnIsLargeChanged));

    private readonly PointerEventHandler _manualScrollHandler;
    private DateTimeOffset _followPausedUntil;
    private bool _isAttached;

    public LyricsPanelControl()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<LyricsViewModel>();
        _manualScrollHandler = (_, _) => _followPausedUntil = DateTimeOffset.UtcNow + ManualScrollGrace;
        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public LyricsViewModel ViewModel { get; }

    /// <summary>Full-screen sizing: larger lines and padding.</summary>
    public bool IsLarge
    {
        get => (bool)GetValue(IsLargeProperty);
        set => SetValue(IsLargeProperty, value);
    }

    private static void OnIsLargeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LyricsPanelControl control)
        {
            control.LinesRepeater.ItemTemplate = (DataTemplate)control.Resources[
                (bool)e.NewValue ? "LargeLineTemplate" : "CompactLineTemplate"];
            control.PlainLyricsText.Style = (Style)Application.Current.Resources[
                (bool)e.NewValue ? "SubtitleTextBlockStyle" : "BodyTextBlockStyle"];
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isAttached)
        {
            return;
        }

        _isAttached = true;
        Bindings.Update();
        ViewModel.ActiveLineChanged += OnActiveLineChanged;
        LinesScroller.AddHandler(PointerWheelChangedEvent, _manualScrollHandler, handledEventsToo: true);
        LinesScroller.AddHandler(PointerPressedEvent, _manualScrollHandler, handledEventsToo: true);
        ViewModel.AttachView();

        // Jump (without animation) to where the song already is.
        DispatcherQueue.TryEnqueue(() => ScrollToLine(ViewModel.ActiveLineIndex, animate: false));
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_isAttached)
        {
            return;
        }

        _isAttached = false;
        ViewModel.ActiveLineChanged -= OnActiveLineChanged;
        LinesScroller.RemoveHandler(PointerWheelChangedEvent, _manualScrollHandler);
        LinesScroller.RemoveHandler(PointerPressedEvent, _manualScrollHandler);
        ViewModel.DetachView();

        // Stop listening to the singleton view model so an unloaded panel can be collected.
        Bindings.StopTracking();
    }

    private void OnActiveLineChanged(object? sender, int index)
    {
        if (DateTimeOffset.UtcNow < _followPausedUntil)
        {
            return;
        }

        ScrollToLine(index, animate: true);
    }

    private void ScrollToLine(int index, bool animate)
    {
        if (index < 0)
        {
            LinesScroller.ChangeView(null, 0, null, disableAnimation: !animate);
            return;
        }

        if (index >= ViewModel.Lines.Count)
        {
            return;
        }

        var element = LinesRepeater.GetOrCreateElement(index);
        element.StartBringIntoView(new BringIntoViewOptions
        {
            VerticalAlignmentRatio = 0.4,
            AnimationDesired = animate
        });
    }

    private void LineButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: LyricLineViewModel line })
        {
            // A deliberate click means "follow from here".
            _followPausedUntil = DateTimeOffset.MinValue;
            ViewModel.SeekToLineCommand.Execute(line);
        }
    }
}
