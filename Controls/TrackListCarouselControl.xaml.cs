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

    private INotifyCollectionChanged? _subscribedCollection;

    public TrackListCarouselControl()
    {
        InitializeComponent();
        Loaded += TrackListCarouselControl_Loaded;
        Unloaded += TrackListCarouselControl_Unloaded;
        ColumnsRepeater.SizeChanged += (_, _) => UpdateScrollButtons();
        HorizontalScrollGuard.Attach(CarouselScrollViewer, CarouselContentHost);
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

        var offset = CarouselScrollViewer.HorizontalOffset;
        var maxOffset = CarouselScrollViewer.ScrollableWidth;
        ScrollLeftButton.IsEnabled = offset > 1.0;
        ScrollRightButton.IsEnabled = maxOffset > 1.0 && offset < maxOffset - 1.0;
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

    private void TrackCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItemViewModel item })
        {
            TrackClicked?.Invoke(this, item);
        }
    }

    private void TrackCard_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TrackItemViewModel item } element)
        {
            var flyout = TrackContextMenuBuilder.Build(item, XamlRoot);
            ContextMenuPlacement.ShowFor(flyout, element, e);
        }
    }

    private void MoreOptionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItemViewModel item } button)
        {
            var flyout = TrackContextMenuBuilder.Build(item, XamlRoot);
            flyout.ShowAt(button, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        }
    }

    private async void LikeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItemViewModel item })
        {
            await TrackContextMenuBuilder.ToggleLikeAsync(item);
        }
    }

    // Row chrome (hover background, artwork play overlay, heart) is shown while a row
    // is hovered or keyboard focus is inside it.
    private readonly HoverChromeTracker _rowChrome = new(
        shownOnHover: ["HoverBackground", "HoverPlayOverlay", "LikeButton"],
        hiddenOnHover: ["NowPlayingHost"]);

    private void TrackRow_PointerEntered(object sender, PointerRoutedEventArgs e) => _rowChrome.OnPointerEntered(sender, e);

    private void TrackRow_PointerExited(object sender, PointerRoutedEventArgs e) => _rowChrome.OnPointerExited(sender, e);

    private void TrackRow_GotFocus(object sender, RoutedEventArgs e) => _rowChrome.OnGotFocus(sender, e);

    private void TrackRow_LostFocus(object sender, RoutedEventArgs e) => _rowChrome.OnLostFocus(sender, e);

    private void TrackRowsRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args) =>
        _rowChrome.Reset(args.Element);
}
