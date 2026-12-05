using System.Collections.Specialized;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace Boombox.Controls;

public sealed partial class TrackListCarouselControl : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title),
        typeof(string),
        typeof(TrackListCarouselControl),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty StraplineProperty = DependencyProperty.Register(
        nameof(Strapline),
        typeof(string),
        typeof(TrackListCarouselControl),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ColumnsSourceProperty = DependencyProperty.Register(
        nameof(ColumnsSource),
        typeof(object),
        typeof(TrackListCarouselControl),
        new PropertyMetadata(null, OnColumnsSourceChanged));

    private readonly ShelfKeyboardNavigation _keyboardNavigation;
    private INotifyCollectionChanged? _subscribedCollection;

    public TrackListCarouselControl()
    {
        InitializeComponent();
        Loaded += TrackListCarouselControl_Loaded;
        Unloaded += TrackListCarouselControl_Unloaded;
        ColumnsRepeater.SizeChanged += (_, _) => UpdateScrollButtons();
        HorizontalScrollGuard.Attach(CarouselScrollViewer, CarouselContentHost);
        _keyboardNavigation = ShelfKeyboardNavigation.AttachToColumns(CarouselContentHost, ColumnsRepeater);
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Strapline
    {
        get => (string)GetValue(StraplineProperty);
        set => SetValue(StraplineProperty, value);
    }

    public object? ColumnsSource
    {
        get => GetValue(ColumnsSourceProperty);
        set => SetValue(ColumnsSourceProperty, value);
    }

    public event EventHandler<TrackItemViewModel>? TrackClicked;
    public event EventHandler? PlayAllClicked;

    private static void OnColumnsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TrackListCarouselControl ctrl)
        {
            // A shelf recycled by the page's ItemsRepeater for another row starts at its first column,
            // not where the previous row was scrolled to.
            ctrl.CarouselScrollViewer?.ChangeView(0, null, null, disableAnimation: true);
            ctrl._keyboardNavigation.Reset();
            ctrl.AttachCollectionChanged(e.NewValue as INotifyCollectionChanged);
            ctrl.QueueButtonStateUpdate();
        }
    }

    private void AttachCollectionChanged(INotifyCollectionChanged? next)
    {
        if (_subscribedCollection is not null)
        {
            _subscribedCollection.CollectionChanged -= OnColumnsCollectionChanged;
            _subscribedCollection = null;
        }

        if (next is not null)
        {
            _subscribedCollection = next;
            _subscribedCollection.CollectionChanged += OnColumnsCollectionChanged;
        }
    }

    private void OnColumnsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        QueueButtonStateUpdate();
    }

    private void TrackListCarouselControl_Loaded(object sender, RoutedEventArgs e)
    {
        AttachCollectionChanged(ColumnsSource as INotifyCollectionChanged);
        QueueButtonStateUpdate();
    }

    private void TrackListCarouselControl_Unloaded(object sender, RoutedEventArgs e)
    {
        AttachCollectionChanged(null);
    }

    private void CarouselScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateScrollButtons();
    }

    private void CarouselScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        UpdateScrollButtons();
    }

    private void QueueButtonStateUpdate()
    {
        DispatcherQueue?.TryEnqueue(UpdateScrollButtons);
    }

    private void UpdateScrollButtons()
    {
        if (CarouselScrollViewer is null)
        {
            return;
        }

        ShelfScrollButtons.Update(CarouselScrollViewer, ScrollLeftButton, ScrollRightButton, _keyboardNavigation);
    }

    private void ScrollLeftButton_Click(object sender, RoutedEventArgs e)
    {
        // Scroll cleanly by 1 column (396 + 12 = 408) or ~1-2 columns on wide windows
        var step = Math.Max(408.0, Math.Floor(CarouselScrollViewer.ViewportWidth / 408.0) * 408.0);
        var target = Math.Max(0.0, CarouselScrollViewer.HorizontalOffset - step);
        CarouselScrollViewer.ChangeView(target, null, null, disableAnimation: false);
    }

    private void ScrollRightButton_Click(object sender, RoutedEventArgs e)
    {
        var step = Math.Max(408.0, Math.Floor(CarouselScrollViewer.ViewportWidth / 408.0) * 408.0);
        var target = Math.Min(CarouselScrollViewer.ScrollableWidth, CarouselScrollViewer.HorizontalOffset + step);
        CarouselScrollViewer.ChangeView(target, null, null, disableAnimation: false);
    }

    private void PlayAllButton_Click(object sender, RoutedEventArgs e)
    {
        PlayAllClicked?.Invoke(this, EventArgs.Empty);
    }

    private void TrackRow_TrackClicked(object? sender, TrackItemViewModel item)
        => TrackClicked?.Invoke(this, item);
}
