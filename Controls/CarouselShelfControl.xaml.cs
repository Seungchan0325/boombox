using System.Collections;
using System.Collections.Specialized;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace Boombox.Controls;

public sealed partial class CarouselShelfControl : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title),
        typeof(string),
        typeof(CarouselShelfControl),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource),
        typeof(object),
        typeof(CarouselShelfControl),
        new PropertyMetadata(null, OnItemsSourceChanged));

    public static readonly DependencyProperty ShowMoreButtonProperty = DependencyProperty.Register(
        nameof(ShowMoreButton),
        typeof(bool),
        typeof(CarouselShelfControl),
        new PropertyMetadata(false));

    public static readonly DependencyProperty MoreButtonTextProperty = DependencyProperty.Register(
        nameof(MoreButtonText),
        typeof(string),
        typeof(CarouselShelfControl),
        new PropertyMetadata("더보기"));

    private INotifyCollectionChanged? _subscribedCollection;

    public CarouselShelfControl()
    {
        InitializeComponent();
        Loaded += CarouselShelfControl_Loaded;
        Unloaded += CarouselShelfControl_Unloaded;
        CardsRepeater.SizeChanged += (_, _) => UpdateScrollButtons();
        HorizontalScrollGuard.Attach(CarouselScrollViewer, CarouselContentHost);
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public object? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public bool ShowMoreButton
    {
        get => (bool)GetValue(ShowMoreButtonProperty);
        set => SetValue(ShowMoreButtonProperty, value);
    }

    public string MoreButtonText
    {
        get => (string)GetValue(MoreButtonTextProperty);
        set => SetValue(MoreButtonTextProperty, value);
    }

    public event EventHandler<BrowseCardViewModel>? CardClicked;
    public event EventHandler? MoreClicked;

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CarouselShelfControl ctrl)
        {
            ctrl.AttachCollectionChanged(e.NewValue as INotifyCollectionChanged);
            ctrl.QueueButtonStateUpdate();
        }
    }

    private void AttachCollectionChanged(INotifyCollectionChanged? next)
    {
        if (_subscribedCollection is not null)
        {
            _subscribedCollection.CollectionChanged -= OnItemsCollectionChanged;
            _subscribedCollection = null;
        }

        if (next is not null)
        {
            _subscribedCollection = next;
            _subscribedCollection.CollectionChanged += OnItemsCollectionChanged;
        }
    }

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        QueueButtonStateUpdate();
    }

    private void CarouselShelfControl_Loaded(object sender, RoutedEventArgs e)
    {
        AttachCollectionChanged(ItemsSource as INotifyCollectionChanged);
        QueueButtonStateUpdate();
    }

    private void CarouselShelfControl_Unloaded(object sender, RoutedEventArgs e)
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
        var step = Math.Max(368.0, CarouselScrollViewer.ViewportWidth * 0.78);
        var target = Math.Max(0.0, CarouselScrollViewer.HorizontalOffset - step);
        CarouselScrollViewer.ChangeView(target, null, null, disableAnimation: false);
    }

    private void ScrollRightButton_Click(object sender, RoutedEventArgs e)
    {
        var step = Math.Max(368.0, CarouselScrollViewer.ViewportWidth * 0.78);
        var target = Math.Min(CarouselScrollViewer.ScrollableWidth, CarouselScrollViewer.HorizontalOffset + step);
        CarouselScrollViewer.ChangeView(target, null, null, disableAnimation: false);
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        MoreClicked?.Invoke(this, EventArgs.Empty);
    }

    private void CardButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowseCardViewModel card })
        {
            CardClicked?.Invoke(this, card);
        }
    }

    private void CardButton_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseCardViewModel card } element
            && BrowseCardMenuBuilder.Build(card, XamlRoot) is { } flyout)
        {
            ContextMenuPlacement.ShowFor(flyout, element, e);
        }
    }

    // Card chrome (hover scrim + ▶ on playable cards) is shown while a card
    // is hovered or keyboard focus is inside it.
    private readonly HoverChromeTracker _cardChrome = new("HoverScrim", "HoverPlayIcon", "HoverPlayButton");

    private void CardPlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowseCardViewModel card })
        {
            _ = App.CurrentApp.Services.GetRequiredService<ShellViewModel>().PlayBrowseItemAsync(card.Item);
        }
    }

    private void Card_PointerEntered(object sender, PointerRoutedEventArgs e) => _cardChrome.OnPointerEntered(sender, e);

    private void Card_PointerExited(object sender, PointerRoutedEventArgs e) => _cardChrome.OnPointerExited(sender, e);

    private void Card_GotFocus(object sender, RoutedEventArgs e) => _cardChrome.OnGotFocus(sender, e);

    private void Card_LostFocus(object sender, RoutedEventArgs e) => _cardChrome.OnLostFocus(sender, e);

    private void CardsRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args) =>
        _cardChrome.Reset(args.Element);

    private void MoreOptionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowseCardViewModel card } button
            && BrowseCardMenuBuilder.Build(card, XamlRoot) is { } flyout)
        {
            flyout.ShowAt(button, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        }
    }
}
