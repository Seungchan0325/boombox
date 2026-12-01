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

    public event EventHandler<BrowseCardViewModel>? CardClicked;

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
