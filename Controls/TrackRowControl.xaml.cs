using Boombox.Core;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace Boombox.Controls;

/// <summary>
/// One song row: click plays, links open the artist or album, and the heart and ▶ appear on hover or
/// focus. Shared so songs look and behave the same everywhere.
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

    public static readonly DependencyProperty ShowLikeProperty = DependencyProperty.Register(
        nameof(ShowLike),
        typeof(bool),
        typeof(TrackRowControl),
        new PropertyMetadata(true));

    public static readonly DependencyProperty IsDimmedProperty = DependencyProperty.Register(
        nameof(IsDimmed),
        typeof(bool),
        typeof(TrackRowControl),
        new PropertyMetadata(false));

    public static readonly DependencyProperty StatusTextProperty = DependencyProperty.Register(
        nameof(StatusText),
        typeof(string),
        typeof(TrackRowControl),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ActionGlyphProperty = DependencyProperty.Register(
        nameof(ActionGlyph),
        typeof(string),
        typeof(TrackRowControl),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ActionLabelProperty = DependencyProperty.Register(
        nameof(ActionLabel),
        typeof(string),
        typeof(TrackRowControl),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty IsActionVisibleProperty = DependencyProperty.Register(
        nameof(IsActionVisible),
        typeof(bool),
        typeof(TrackRowControl),
        new PropertyMetadata(true));

    public static readonly DependencyProperty IsSingleTabStopProperty = DependencyProperty.Register(
        nameof(IsSingleTabStop),
        typeof(bool),
        typeof(TrackRowControl),
        new PropertyMetadata(false, OnIsSingleTabStopChanged));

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

    /// <summary>False where the saved like state may be out of date.</summary>
    public bool ShowLike
    {
        get => (bool)GetValue(ShowLikeProperty);
        set => SetValue(ShowLikeProperty, value);
    }

    /// <summary>Fades the song, e.g. while it's still downloading. It can still be clicked.</summary>
    public bool IsDimmed
    {
        get => (bool)GetValue(IsDimmedProperty);
        set => SetValue(IsDimmedProperty, value);
    }

    /// <summary>Optional text on the right, e.g. the download state.</summary>
    public string StatusText
    {
        get => (string)GetValue(StatusTextProperty);
        set => SetValue(StatusTextProperty, value);
    }

    /// <summary>Icon of an extra button before ⋮, e.g. add or remove. Empty for none.</summary>
    public string ActionGlyph
    {
        get => (string)GetValue(ActionGlyphProperty);
        set => SetValue(ActionGlyphProperty, value);
    }

    public string ActionLabel
    {
        get => (string)GetValue(ActionLabelProperty);
        set => SetValue(ActionLabelProperty, value);
    }

    public bool IsActionVisible
    {
        get => (bool)GetValue(IsActionVisibleProperty);
        set => SetValue(IsActionVisibleProperty, value);
    }

    /// <summary>Makes the links and buttons reachable with F2 instead of Tab. For shelves (see <see cref="ShelfKeyboardNavigation"/>).</summary>
    public bool IsSingleTabStop
    {
        get => (bool)GetValue(IsSingleTabStopProperty);
        set => SetValue(IsSingleTabStopProperty, value);
    }

    /// <summary>Builds the ⋮ / right-click menu; null uses the standard track menu.</summary>
    public Func<TrackItemViewModel, MenuFlyout>? MenuFactory { get; set; }

    public event EventHandler<TrackItemViewModel>? TrackClicked;
    public event EventHandler<TrackItemViewModel>? ActionClicked;

    // Raised by the row's button, which doesn't pass them on to its parents.
    public event TypedEventHandler<UIElement, DragStartingEventArgs>? RowDragStarting;
    public event TypedEventHandler<UIElement, DropCompletedEventArgs>? RowDropCompleted;

    /// <summary>Picture width: 16:9 for a list of videos / episodes, otherwise square.</summary>
    public static double ThumbnailWidth(bool wide) => wide ? 86 : 48;

    public static int ThumbnailDecodeWidth(bool wide) => wide ? 172 : 96;

    public static GridLength ThumbnailColumn(bool wide) => new(ThumbnailWidth(wide));

    // Wide song lists (TrackItemViewModel.ListColumns): title and artists, album, play count.
    public static GridLength AlbumColumn(int columns) => columns > 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

    public static GridLength MainColumn(int columns) => new(columns > 0 ? 1.4 : 1, GridUnitType.Star);

    public static GridLength PlaysColumn(int columns) => new(columns >= 2 ? PlaysColumnWidth : 0);

    public const double PlaysColumnWidth = 112;

    public static Visibility ColumnVisibility(int columns, int needed) => columns >= needed ? Visibility.Visible : Visibility.Collapsed;

    public static Thickness LeadingInset(bool hasRank, bool showIndex) => new(hasRank || showIndex ? 44 : 0, 0, 0, 0);

    /// <summary>Keeps text clear of the actions on the right.</summary>
    public static Thickness ContentPadding(bool showDuration, string statusText, string actionGlyph)
        => new(
            8,
            0,
            84 + (showDuration ? 60 : 0) + (string.IsNullOrEmpty(statusText) ? 0 : 134) + (string.IsNullOrEmpty(actionGlyph) ? 0 : 40),
            0);

    public static double ContentOpacity(bool isAvailable, bool isDimmed)
        => UiFormat.AvailabilityOpacity(isAvailable && !isDimmed);

    private static void OnItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // Rows are recycled: don't carry the hover state over to another song.
        var row = (TrackRowControl)d;
        row._chrome.Reset(row.RowRoot);
    }

    private static void OnIsSingleTabStopChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var row = (TrackRowControl)d;
        var isSingle = (bool)e.NewValue;
        row.RowRoot.TabFocusNavigation = isSingle ? KeyboardNavigationMode.Once : KeyboardNavigationMode.Local;
        AutomationProperties.SetHelpText(row.RowButton, isSingle ? Loc.Get("Shelf_ItemHelpText") : string.Empty);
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

    private void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (Item is { } item)
        {
            ActionClicked?.Invoke(this, item);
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
