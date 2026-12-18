using System.ComponentModel;
using System.Diagnostics;
using Boombox.Core;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace Boombox.Controls;

/// <summary>
/// Time-synced lyrics: large lines that spring upward one after another as the song moves on, with
/// the sung line bright and slightly larger. Instrumental breaks show three dots that fill up.
/// Scrolling (wheel, touch, keyboard focus) pauses following; clicking a line plays from it.
/// </summary>
/// <remarks>
/// Every line has its own springs, stepped once per frame. They set ordinary render transforms, so
/// clicks and UI Automation always match what's on screen. Frames are only requested while
/// something is moving.
/// </remarks>
public sealed partial class SyncedLyricsControl : UserControl
{
    /// <summary>Following resumes this long after the last scroll.</summary>
    private static readonly TimeSpan BrowseTimeout = TimeSpan.FromSeconds(4);

    // Extra space around the viewport in which lines are still animated rather than moved at once.
    private const double AnimationMargin = 240;

    public static readonly DependencyProperty IsLargeProperty = DependencyProperty.Register(
        nameof(IsLarge),
        typeof(bool),
        typeof(SyncedLyricsControl),
        new PropertyMetadata(false, static (d, _) => ((SyncedLyricsControl)d).UpdateSizes()));

    private readonly LyricsViewModel _viewModel;
    private readonly DispatcherQueueTimer _browseTimer;
    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibilitySettings = new();
    private readonly List<LineVisual> _lines = [];

    private int _focusIndex;
    private double _scroll;
    private bool _isBrowsing;
    private bool _isAttached;
    private bool _isRendering;
    private bool _isHighContrast;

    // Only while loaded. ActualThemeChanged isn't raised in the now-playing view, which is always dark.
    private ThemeSettings? _themeSettings;
    private long? _lastFrame;
    private double _breathTime;

    public SyncedLyricsControl()
    {
        _viewModel = App.CurrentApp.Services.GetRequiredService<LyricsViewModel>();
        InitializeComponent();

        _browseTimer = DispatcherQueue.CreateTimer();
        _browseTimer.Interval = BrowseTimeout;
        _browseTimer.IsRepeating = false;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += (_, _) =>
        {
            // The edge brushes hold the text color. While unloaded there are no lines; OnLoaded builds them.
            if (_isAttached)
            {
                _isHighContrast = _accessibilitySettings.HighContrast;
                Rebuild();
            }
        };
    }

    /// <summary>Now-playing sizing: text that grows with the available width.</summary>
    public bool IsLarge
    {
        get => (bool)GetValue(IsLargeProperty);
        set => SetValue(IsLargeProperty, value);
    }

    // Where the top of the sung line rests, as a share of the height.
    private double AnchorRatio => IsLarge ? 0.36 : 0.28;

    private double FadeHeight => IsLarge ? 72 : 40;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isAttached)
        {
            return;
        }

        _isAttached = true;
        _isHighContrast = _accessibilitySettings.HighContrast;
        if (App.CurrentApp.MainWindow is { IsClosed: false } window)
        {
            _themeSettings = ThemeSettings.CreateForWindowId(window.AppWindow.Id);
            _themeSettings.Changed += OnThemeSettingsChanged;
        }

        // Only while loaded: the GC can't see the cycle through a timer's handler back to this control,
        // so a handler left on it keeps the control alive.
        _browseTimer.Tick += OnBrowseTimerTick;
        _viewModel.ActiveLineChanged += OnActiveLineChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Rebuild();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isAttached = false;
        if (_themeSettings is { } themeSettings)
        {
            themeSettings.Changed -= OnThemeSettingsChanged;
            _themeSettings = null;
        }

        _browseTimer.Stop();
        _browseTimer.Tick -= OnBrowseTimerTick;
        _viewModel.ActiveLineChanged -= OnActiveLineChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        StopRendering();
        ClearLines();
    }

    private void OnBrowseTimerTick(DispatcherQueueTimer sender, object args) => StopBrowsing();

    private void OnThemeSettingsChanged(ThemeSettings sender, object args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_themeSettings is { } settings && settings.HighContrast != _isHighContrast)
        {
            _isHighContrast = settings.HighContrast;
            Rebuild();
        }
    });

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LyricsViewModel.State):
                Rebuild();
                break;

            case nameof(LyricsViewModel.IsFollowing):
                StartRendering(); // Break dots only move while the song plays.
                break;
        }
    }

    private void OnActiveLineChanged(object? sender, int index) => Retarget(animate: true);

    // ── Lines ───────────────────────────────────────────────────────────────────

    private void Rebuild()
    {
        ClearLines();
        if (_viewModel.State != LyricsViewState.Synced)
        {
            return;
        }

        foreach (var line in _viewModel.Lines)
        {
            var visual = new LineVisual(line, CreateContent(line));
            visual.Button.Style = (Style)Resources["LyricLineButtonStyle"];
            visual.Button.ManipulationMode = Viewport.ManipulationMode; // Lets a touch on a line scroll.
            visual.Button.Click += LineButton_Click;
            visual.Button.GotFocus += LineButton_GotFocus;
            AutomationProperties.SetAutomationId(visual.Button, "LyricLineButton");
            AutomationProperties.SetName(visual.Button, line.IsBreak ? Loc.Get("Lyrics_Break") : line.Text);
            _lines.Add(visual);
            LinesPanel.Children.Add(visual.Button);
        }

        UpdateSizes();
        Relayout();
    }

    private void ClearLines()
    {
        foreach (var line in _lines)
        {
            line.Button.Click -= LineButton_Click;
            line.Button.GotFocus -= LineButton_GotFocus;
        }

        LinesPanel.Children.Clear();
        _lines.Clear();
        _browseTimer.Stop();
        _isBrowsing = false;
        _focusIndex = 0;
    }

    private FrameworkElement CreateContent(LyricLineViewModel line)
    {
        if (!line.IsBreak)
        {
            var text = new TextBlock
            {
                Text = LyricsVisuals.KeepWordsTogether(line.Text),
                Style = (Style)Resources["LyricTextStyle"]
            };

            // Screen readers get the button's name: the plain text, without the word joiners.
            AutomationProperties.SetAccessibilityView(text, AccessibilityView.Raw);
            return text;
        }

        var dots = new StackPanel { Orientation = Orientation.Horizontal };
        if (line.ShowsBreakDots)
        {
            for (var i = 0; i < 3; i++)
            {
                dots.Children.Add(new Ellipse { Style = (Style)Resources["LyricDotStyle"] });
            }
        }

        return dots;
    }

    private void UpdateSizes()
    {
        var fontSize = IsLarge ? Math.Clamp(Viewport.ActualWidth / 19, 24, 46) : 22;
        foreach (var line in _lines)
        {
            line.Button.Padding = IsLarge
                ? new Thickness(16, fontSize * 0.3, 16, fontSize * 0.34)
                : new Thickness(10, 7, 10, 8);

            if (line.Content is TextBlock text)
            {
                text.FontSize = fontSize;
                text.LineHeight = Math.Round(fontSize * 1.24);
            }
            else if (line.Content is StackPanel dots)
            {
                // A break keeps its space when it isn't playing, so the other lines never jump.
                var size = Math.Round(fontSize * 0.36);
                dots.Spacing = size * 0.6;
                dots.Height = line.Line.ShowsBreakDots ? size * 1.5 : 0;
                foreach (var dot in dots.Children.OfType<Ellipse>())
                {
                    dot.Width = dot.Height = size;
                }
            }
        }
    }

    private void Viewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ViewportClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
        LinesPanel.Width = e.NewSize.Width;
        UpdateSizes();
        Relayout();
    }

    private void LinesPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        MeasureLines();
        Retarget(animate: false);
    }

    /// <summary>Measures the lines again and puts them straight where they belong.</summary>
    private void Relayout()
    {
        if (_lines.Count == 0 || Viewport.ActualHeight <= 0)
        {
            return;
        }

        LinesPanel.Width = Viewport.ActualWidth;
        LinesPanel.UpdateLayout();
        MeasureLines();
        Retarget(animate: false);
    }

    private void MeasureLines()
    {
        // The edge brushes depend on the viewport's height; they're created again when needed.
        foreach (var line in _lines)
        {
            if (line is { EdgeBrush: not null, Content: TextBlock text })
            {
                line.EdgeBrush = null;
                text.ClearValue(TextBlock.ForegroundProperty);
            }
        }

        // ActualOffset is the layout position, without the render transform.
        foreach (var line in _lines)
        {
            line.Top = line.Button.ActualOffset.Y;
            line.Height = line.Button.ActualHeight;
        }
    }

    // ── Movement ────────────────────────────────────────────────────────────────

    /// <summary>
    /// The line to highlight: the sung one, except that a short pause keeps the line before it.
    /// -1 before the first line.
    /// </summary>
    private int FindHighlightedIndex()
    {
        var index = Math.Min(_viewModel.ActiveLineIndex, _lines.Count - 1);
        while (index > 0 && _lines[index].Line is { IsBreak: true, ShowsBreakDots: false })
        {
            index--;
        }

        return index;
    }

    private void Retarget(bool animate)
    {
        if (_lines.Count == 0 || Viewport.ActualHeight <= 0)
        {
            return;
        }

        var highlighted = FindHighlightedIndex();
        var previousFocus = _focusIndex;
        _focusIndex = Math.Max(0, highlighted);
        if (!_isBrowsing)
        {
            _scroll = ScrollFor(_focusIndex);
        }

        animate = animate && _uiSettings.AnimationsEnabled;
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            var isActive = i == highlighted;
            var opacity = line.Line.IsBreak
                ? (isActive && line.Line.ShowsBreakDots ? 1.0 : 0.0)
                : LyricsVisuals.LineOpacity(highlighted < 0 ? i + 1 : i - highlighted, _isBrowsing, _isHighContrast);
            var scale = isActive ? LyricsVisuals.ActiveScale : LyricsVisuals.InactiveScale;

            // An inactive break is invisible, so it can't be clicked or focused.
            line.Button.IsHitTestVisible = !line.Line.IsBreak || opacity > 0;
            line.Button.IsTabStop = line.Button.IsHitTestVisible;

            if (animate && (IsNearViewport(line, line.Y.Value) || IsNearViewport(line, _scroll)))
            {
                var delay = _isBrowsing ? 0 : LyricsVisuals.StaggerDelay(i, previousFocus, _focusIndex);
                line.Y.SetTarget(_scroll, delay);
                line.Scale.SetTarget(scale);
                line.Opacity.SetTarget(opacity);
            }
            else
            {
                line.Y.Snap(_scroll);
                line.Scale.Snap(scale);
                line.Opacity.Snap(opacity);
            }

            ApplyVisual(line);
        }

        StartRendering();
    }

    private double ScrollFor(int index) => (Viewport.ActualHeight * AnchorRatio) - _lines[index].Top;

    private bool IsNearViewport(LineVisual line, double scroll)
        => line.Top + scroll + line.Height > -AnimationMargin &&
           line.Top + scroll < Viewport.ActualHeight + AnimationMargin;

    private void ApplyVisual(LineVisual line)
    {
        line.Transform.TranslateY = line.Y.Value;
        line.Transform.ScaleX = line.Transform.ScaleY = line.Scale.Value;

        var top = line.Top + line.Y.Value;
        var fade = 1.0;
        if (!_isHighContrast)
        {
            if (line.Content is TextBlock text)
            {
                FadeTextAtEdges(line, text, top);
            }
            else
            {
                fade = LyricsVisuals.EdgeFade(top, top + line.Height, Viewport.ActualHeight, FadeHeight);
            }
        }

        line.Content.Opacity = Math.Clamp(line.Opacity.Value, 0, 1) * fade;
    }

    /// <summary>
    /// Fades only the part of a line that is close to the top or bottom, so a long line doesn't
    /// vanish when one of its rows reaches the edge. The gradient spans the whole viewport, in the
    /// text's own coordinates. Lines away from the edges keep their normal, cheaper brush.
    /// </summary>
    private void FadeTextAtEdges(LineVisual line, TextBlock text, double top)
    {
        var height = Viewport.ActualHeight;
        var isVisible = top + line.Height > 0 && top < height;
        if (!isVisible || (top >= FadeHeight && top + line.Height <= height - FadeHeight))
        {
            if (line.EdgeBrush is not null)
            {
                line.EdgeBrush = null;
                text.ClearValue(TextBlock.ForegroundProperty);
            }

            return;
        }

        if (line.EdgeBrush is null)
        {
            if (text.Foreground is not SolidColorBrush { Color: var color })
            {
                return;
            }

            var transparent = color with { A = 0 };
            var edge = Math.Min(FadeHeight / height, 0.5);
            line.EdgeBrush = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                GradientStops =
                {
                    new GradientStop { Color = transparent, Offset = 0 },
                    new GradientStop { Color = color, Offset = edge },
                    new GradientStop { Color = color, Offset = 1 - edge },
                    new GradientStop { Color = transparent, Offset = 1 }
                }
            };
            text.Foreground = line.EdgeBrush;
        }

        // The line is scaled around its vertical center, and the text sits below the top padding.
        double ToText(double y)
            => ((y - top - (line.Height / 2)) / line.Scale.Value) + (line.Height / 2) - line.Button.Padding.Top;

        line.EdgeBrush.StartPoint = new Point(0, ToText(0));
        line.EdgeBrush.EndPoint = new Point(0, ToText(height));
    }

    private void StartRendering()
    {
        if (_isAttached && !_isRendering && _lines.Count > 0)
        {
            _isRendering = true;
            _lastFrame = null;
            CompositionTarget.Rendering += OnRendering;
        }
    }

    private void StopRendering()
    {
        if (_isRendering)
        {
            _isRendering = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }

    private void OnRendering(object? sender, object e)
    {
        // Frames are timed with a Stopwatch, not RenderingEventArgs.RenderingTime: under NativeAOT the
        // args arrive as a plain IInspectable, the cast throws InvalidCastException, and an exception
        // in a XAML event handler ends the process.
        var now = Stopwatch.GetTimestamp();
        var elapsed = _lastFrame is { } last ? Stopwatch.GetElapsedTime(last, now).TotalSeconds : 0;
        _lastFrame = now;

        var isMoving = false;
        foreach (var line in _lines)
        {
            if (line.IsSettled)
            {
                continue;
            }

            line.Step(elapsed);
            ApplyVisual(line);
            isMoving = true;
        }

        if (!UpdateBreakDots(elapsed) && !isMoving)
        {
            StopRendering();
        }
    }

    /// <summary>Fills the dots of the current break. Returns true while they need more frames.</summary>
    private bool UpdateBreakDots(double elapsed)
    {
        var index = FindHighlightedIndex();
        if (index < 0 || _lines[index] is not { Line.ShowsBreakDots: true, Content: StackPanel dots } line)
        {
            return false;
        }

        var progress = _viewModel.GetBreakProgress(line.Line);
        for (var i = 0; i < dots.Children.Count; i++)
        {
            dots.Children[i].Opacity = LyricsVisuals.BreakDotOpacity(i, progress);
        }

        if (!_viewModel.IsFollowing)
        {
            return false;
        }

        if (_uiSettings.AnimationsEnabled)
        {
            // A slow breath, on top of the line's own scale.
            _breathTime += elapsed;
            var breath = 1 + (0.06 * Math.Sin(_breathTime * 2 * Math.PI / 3));
            line.Transform.ScaleX = line.Transform.ScaleY = line.Scale.Value * breath;
        }

        return true;
    }

    // ── Input ───────────────────────────────────────────────────────────────────

    private void Viewport_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        BrowseTo(_scroll + e.GetCurrentPoint(Viewport).Properties.MouseWheelDelta, animate: true);
        e.Handled = true;
    }

    private void Viewport_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        // Dragging with the mouse isn't scrolling on Windows.
        if (e.PointerDeviceType != PointerDeviceType.Mouse)
        {
            BrowseTo(_scroll + e.Delta.Translation.Y, animate: false);
            e.Handled = true;
        }
    }

    private void BrowseTo(double scroll, bool animate)
    {
        if (_lines.Count == 0)
        {
            return;
        }

        _isBrowsing = true;
        _scroll = Math.Clamp(scroll, ScrollFor(_lines.Count - 1), ScrollFor(0));
        Retarget(animate);
        _browseTimer.Stop();
        _browseTimer.Start();
    }

    private void StopBrowsing()
    {
        _browseTimer.Stop();
        if (_isBrowsing)
        {
            _isBrowsing = false;
            Retarget(animate: true);
        }
    }

    private void LineButton_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is Button { FocusState: FocusState.Keyboard } button &&
            _lines.FindIndex(l => ReferenceEquals(l.Button, button)) is >= 0 and var index)
        {
            BrowseTo(ScrollFor(index), animate: true);
        }
    }

    private void LineButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lines.Find(l => ReferenceEquals(l.Button, sender)) is { } line)
        {
            // A deliberate click means "follow from here".
            _browseTimer.Stop();
            _isBrowsing = false;
            _viewModel.SeekToLineCommand.Execute(line.Line);
            Retarget(animate: true);
        }
    }

    private sealed class LineVisual
    {
        public LineVisual(LyricLineViewModel line, FrameworkElement content)
        {
            Line = line;
            Content = content;
            Button = new Button
            {
                Content = content,
                RenderTransform = Transform,
                RenderTransformOrigin = new Point(0, 0.5)
            };
            Scale.Snap(LyricsVisuals.InactiveScale);
        }

        public LyricLineViewModel Line { get; }
        public FrameworkElement Content { get; }
        public Button Button { get; }
        public CompositeTransform Transform { get; } = new();

        public SpringValue Y { get; } = new(stiffness: 95, dampingRatio: 0.86, precision: 0.1);
        public SpringValue Scale { get; } = new(stiffness: 110, dampingRatio: 0.9, precision: 0.0005);
        public SpringValue Opacity { get; } = new(stiffness: 90, dampingRatio: 1, precision: 0.002);

        /// <summary>Set while the line is close to the top or bottom edge.</summary>
        public LinearGradientBrush? EdgeBrush { get; set; }

        public double Top { get; set; }
        public double Height { get; set; }

        public bool IsSettled => Y.IsSettled && Scale.IsSettled && Opacity.IsSettled;

        public void Step(double seconds)
        {
            Y.Step(seconds);
            Scale.Step(seconds);
            Opacity.Step(seconds);
        }
    }
}
