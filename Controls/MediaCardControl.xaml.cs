using Boombox.Core;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace Boombox.Controls;

/// <summary>
/// One album, playlist, artist or video card. Shared so cards look and behave the same in the
/// shelves on Home and in the grids on Library and Search.
/// </summary>
public sealed partial class MediaCardControl : UserControl
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item),
        typeof(BrowseCardViewModel),
        typeof(MediaCardControl),
        new PropertyMetadata(null, OnItemChanged));

    public static readonly DependencyProperty IsSingleTabStopProperty = DependencyProperty.Register(
        nameof(IsSingleTabStop),
        typeof(bool),
        typeof(MediaCardControl),
        new PropertyMetadata(false, OnIsSingleTabStopChanged));

    public static readonly DependencyProperty IsFluidProperty = DependencyProperty.Register(
        nameof(IsFluid),
        typeof(bool),
        typeof(MediaCardControl),
        new PropertyMetadata(false, OnIsFluidChanged));

    public static readonly DependencyProperty FluidSizeProperty = DependencyProperty.Register(
        nameof(FluidSize),
        typeof(double),
        typeof(MediaCardControl),
        new PropertyMetadata(double.NaN));

    /// <summary>What a fluid card reports as its width, so the grid's column count doesn't follow the card.</summary>
    private const double FluidMeasureWidth = 168;

    // Shown while the card is hovered or keyboard focus is inside it.
    private readonly HoverChromeTracker _chrome = new("HoverScrim", "HoverPlayIcon", "HoverPlayButton");

    public MediaCardControl()
    {
        InitializeComponent();
    }

    public BrowseCardViewModel? Item
    {
        get => (BrowseCardViewModel?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    /// <summary>Makes the links and buttons reachable with F2 instead of Tab. For shelves (see <see cref="ShelfKeyboardNavigation"/>).</summary>
    public bool IsSingleTabStop
    {
        get => (bool)GetValue(IsSingleTabStopProperty);
        set => SetValue(IsSingleTabStopProperty, value);
    }

    /// <summary>
    /// For a grid that stretches its cells (UniformGridLayout ItemsStretch="Fill"): the card and its
    /// square artwork take the cell's width, and the title and subtitle get two lines each, in
    /// slots of a fixed height so every cell measures the same as the first.
    /// </summary>
    public bool IsFluid
    {
        get => (bool)GetValue(IsFluidProperty);
        set => SetValue(IsFluidProperty, value);
    }

    /// <summary>The card's width while <see cref="IsFluid"/>; NaN otherwise.</summary>
    public double FluidSize
    {
        get => (double)GetValue(FluidSizeProperty);
        private set => SetValue(FluidSizeProperty, value);
    }

    public event EventHandler<BrowseCardViewModel>? CardClicked;

    public static double CardWidth(double artworkWidth, double fluidSize) => double.IsNaN(fluidSize) ? artworkWidth : double.NaN;

    public static double ArtWidth(double artworkWidth, double fluidSize) => double.IsNaN(fluidSize) ? artworkWidth : fluidSize;

    public static double ArtHeight(double fluidSize) => double.IsNaN(fluidSize) ? BrowseCardViewModel.ArtworkHeight : fluidSize;

    public static int ArtDecodeWidth(int decodeWidth, double fluidSize) => double.IsNaN(fluidSize) ? decodeWidth : 420;

    public static CornerRadius ArtCorner(double cornerRadius, bool isArtist, double fluidSize)
        => new(double.IsNaN(fluidSize) ? cornerRadius : isArtist ? fluidSize / 2 : cornerRadius);

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        return IsFluid ? new Windows.Foundation.Size(Math.Min(size.Width, FluidMeasureWidth), size.Height) : size;
    }

    private static void OnIsFluidChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var card = (MediaCardControl)d;
        if (!(bool)e.NewValue)
        {
            return;
        }

        card.HorizontalAlignment = HorizontalAlignment.Stretch;
        SetTwoLines(card.TitleText, lineHeight: 20);
        SetTwoLines(card.SubtitleText, lineHeight: 18);
        card.SubtitleText.VerticalAlignment = VerticalAlignment.Top;
        card.MoreButton.VerticalAlignment = VerticalAlignment.Top;
        card.MoreButton.Margin = new Thickness(0, -6, 0, 0);
        card.SizeChanged += (_, args) =>
        {
            var width = Math.Round(args.NewSize.Width);
            if (width > 0 && (double.IsNaN(card.FluidSize) || Math.Abs(width - card.FluidSize) >= 1))
            {
                card.FluidSize = width;
            }
        };
    }

    private static void SetTwoLines(TextBlock text, double lineHeight)
    {
        text.TextWrapping = TextWrapping.WrapWholeWords;
        text.MaxLines = 2;
        text.LineHeight = lineHeight;
        text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        text.Height = lineHeight * 2;
    }

    private static void OnItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // Cards are recycled: don't carry the hover state over to another item.
        var card = (MediaCardControl)d;
        card._chrome.Reset(card.CardRoot);
    }

    private static void OnIsSingleTabStopChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var card = (MediaCardControl)d;
        var isSingle = (bool)e.NewValue;
        card.CardRoot.TabFocusNavigation = isSingle ? KeyboardNavigationMode.Once : KeyboardNavigationMode.Local;
        AutomationProperties.SetHelpText(card.CardButton, isSingle ? Loc.Get("Shelf_ItemHelpText") : string.Empty);
    }

    private void CardRoot_PointerEntered(object sender, PointerRoutedEventArgs e) => _chrome.OnPointerEntered(sender, e);

    private void CardRoot_PointerExited(object sender, PointerRoutedEventArgs e) => _chrome.OnPointerExited(sender, e);

    private void CardRoot_GotFocus(object sender, RoutedEventArgs e) => _chrome.OnGotFocus(sender, e);

    private void CardRoot_LostFocus(object sender, RoutedEventArgs e) => _chrome.OnLostFocus(sender, e);

    private void CardButton_Click(object sender, RoutedEventArgs e)
    {
        if (Item is { } item)
        {
            CardClicked?.Invoke(this, item);
        }
    }

    private void CardButton_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (Item is { } item && BrowseCardMenuBuilder.Build(item, XamlRoot) is { } flyout)
        {
            ContextMenuPlacement.ShowFor(flyout, CardButton, e);
        }
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (Item is { } item)
        {
            _ = App.CurrentApp.Services.GetRequiredService<ShellViewModel>().PlayBrowseItemAsync(item.Item);
        }
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (Item is { } item && BrowseCardMenuBuilder.Build(item, XamlRoot) is { } flyout)
        {
            flyout.ShowAt(MoreButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        }
    }
}
