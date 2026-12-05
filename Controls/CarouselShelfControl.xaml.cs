using System.Collections;
using System.Collections.Specialized;
using Boombox.Core;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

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
        new PropertyMetadata(Loc.Get("Common_More")));

    private readonly ShelfKeyboardNavigation _keyboardNavigation;
    private INotifyCollectionChanged? _subscribedCollection;

    public CarouselShelfControl()
    {
        InitializeComponent();
        Loaded += CarouselShelfControl_Loaded;
        Unloaded += CarouselShelfControl_Unloaded;
        CardsRepeater.SizeChanged += (_, _) => UpdateScrollButtons();
        HorizontalScrollGuard.Attach(CarouselScrollViewer, CarouselContentHost);
        _keyboardNavigation = ShelfKeyboardNavigation.Attach(CarouselContentHost, CardsRepeater);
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
            // A shelf recycled by the page's ItemsRepeater for another row starts at its first card,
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

        ShelfScrollButtons.Update(CarouselScrollViewer, ScrollLeftButton, ScrollRightButton, _keyboardNavigation);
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

    private void Card_CardClicked(object? sender, BrowseCardViewModel card) => CardClicked?.Invoke(this, card);
}
