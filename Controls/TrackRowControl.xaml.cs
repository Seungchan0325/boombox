using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace Boombox.Controls;

/// <summary>
/// One song row: click plays, links open the artist or album, and the heart and ▶ appear on hover or
/// focus. Shared so songs look and behave the same on Home and on album / playlist pages.
/// </summary>
public sealed partial class TrackRowControl : UserControl
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item),
        typeof(TrackItemViewModel),
        typeof(TrackRowControl),
        new PropertyMetadata(null, OnItemChanged));

    public static readonly DependencyProperty ShowIndexProperty = DependencyProperty.Register(
        nameof(ShowIndex),
        typeof(bool),
        typeof(TrackRowControl),
        new PropertyMetadata(false));

    public static readonly DependencyProperty ShowDurationProperty = DependencyProperty.Register(
        nameof(ShowDuration),
        typeof(bool),
        typeof(TrackRowControl),
        new PropertyMetadata(false));

    public static readonly DependencyProperty IsRowDraggableProperty = DependencyProperty.Register(
        nameof(IsRowDraggable),
        typeof(bool),
        typeof(TrackRowControl),
        new PropertyMetadata(false));

    private readonly HoverChromeTracker _chrome = new(
        shownOnHover: ["HoverBackground", "HoverPlayOverlay", "LikeButton"],
        hiddenOnHover: ["NowPlayingHost"]);

    public TrackRowControl()
    {
        InitializeComponent();
    }

    public TrackItemViewModel? Item
    {
        get => (TrackItemViewModel?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    /// <summary>Shows the track number where charts show the rank.</summary>
    public bool ShowIndex
    {
        get => (bool)GetValue(ShowIndexProperty);
        set => SetValue(ShowIndexProperty, value);
    }

    public bool ShowDuration
    {
        get => (bool)GetValue(ShowDurationProperty);
        set => SetValue(ShowDurationProperty, value);
    }

    /// <summary>Lets the row start a drag; the page decides in <see cref="RowDragStarting"/>.</summary>
    public bool IsRowDraggable
    {
        get => (bool)GetValue(IsRowDraggableProperty);
        set => SetValue(IsRowDraggableProperty, value);
    }

    /// <summary>Builds the ⋮ / right-click menu; null uses the standard track menu.</summary>
    public Func<TrackItemViewModel, MenuFlyout>? MenuFactory { get; set; }

    public event EventHandler<TrackItemViewModel>? TrackClicked;

    // Raised by the row's button, which doesn't pass them on to its parents.
    public event TypedEventHandler<UIElement, DragStartingEventArgs>? RowDragStarting;
    public event TypedEventHandler<UIElement, DropCompletedEventArgs>? RowDropCompleted;

    public static Thickness LeadingInset(bool hasRank, bool showIndex) => new(hasRank || showIndex ? 44 : 0, 0, 0, 0);

    /// <summary>Keeps text clear of the actions on the right.</summary>
    public static Thickness ContentPadding(bool showDuration) => new(8, 0, showDuration ? 144 : 84, 0);

    private static void OnItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // Rows are recycled: don't carry the hover state over to another song.
        var row = (TrackRowControl)d;
        row._chrome.Reset(row.RowRoot);
    }

    private void RowRoot_PointerEntered(object sender, PointerRoutedEventArgs e) => _chrome.OnPointerEntered(sender, e);

    private void RowRoot_PointerExited(object sender, PointerRoutedEventArgs e) => _chrome.OnPointerExited(sender, e);

    private void RowRoot_GotFocus(object sender, RoutedEventArgs e) => _chrome.OnGotFocus(sender, e);

    private void RowRoot_LostFocus(object sender, RoutedEventArgs e) => _chrome.OnLostFocus(sender, e);

    private void RowButton_Click(object sender, RoutedEventArgs e)
    {
        if (Item is { } item)
        {
            TrackClicked?.Invoke(this, item);
        }
    }

    private void RowButton_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (Item is { } item)
        {
            ContextMenuPlacement.ShowFor(BuildMenu(item), RowButton, e);
        }
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (Item is { } item)
        {
            BuildMenu(item).ShowAt(MoreButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        }
    }

    private MenuFlyout BuildMenu(TrackItemViewModel item)
        => MenuFactory?.Invoke(item) ?? TrackContextMenuBuilder.Build(item, XamlRoot);

    private async void LikeButton_Click(object sender, RoutedEventArgs e)
    {
        if (Item is { } item)
        {
            await TrackContextMenuBuilder.ToggleLikeAsync(item);
        }
    }

    private void RowButton_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (RowDragStarting is null)
        {
            args.Cancel = true;
            return;
        }

        RowDragStarting(this, args);
    }

    private void RowButton_DropCompleted(UIElement sender, DropCompletedEventArgs args)
        => RowDropCompleted?.Invoke(this, args);
}
