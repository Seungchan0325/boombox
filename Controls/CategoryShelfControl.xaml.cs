using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Controls;

/// <summary>
/// Mood / genre buttons under a heading: either a shelf of columns that scrolls sideways
/// (explore) or a grid that wraps to the page width (the moods &amp; genres page).
/// </summary>
public sealed partial class CategoryShelfControl : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title),
        typeof(string),
        typeof(CategoryShelfControl),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource),
        typeof(object),
        typeof(CategoryShelfControl),
        new PropertyMetadata(null, OnItemsChanged));

    public static readonly DependencyProperty RowCountProperty = DependencyProperty.Register(
        nameof(RowCount),
        typeof(int),
        typeof(CategoryShelfControl),
        new PropertyMetadata(1, OnItemsChanged));

    public static readonly DependencyProperty WrapsItemsProperty = DependencyProperty.Register(
        nameof(WrapsItems),
        typeof(bool),
        typeof(CategoryShelfControl),
        new PropertyMetadata(false, OnItemsChanged));

    public static readonly DependencyProperty ShowMoreButtonProperty = DependencyProperty.Register(
        nameof(ShowMoreButton),
        typeof(bool),
        typeof(CategoryShelfControl),
        new PropertyMetadata(false));

    private readonly ShelfKeyboardNavigation _shelfNavigation;
    private readonly ShelfKeyboardNavigation _gridNavigation;

    public CategoryShelfControl()
    {
        InitializeComponent();
        ShelfRepeater.SizeChanged += (_, _) => UpdateScrollButtons();
        HorizontalScrollGuard.Attach(ShelfScrollViewer, ShelfContentHost);
        _shelfNavigation = ShelfKeyboardNavigation.Attach(ShelfContentHost, ShelfRepeater, () => ShelfLayout.Rows);
        // Left and Right go through the grid in order, as in a GridView.
        _gridNavigation = ShelfKeyboardNavigation.Attach(GridRepeater, GridRepeater);
        ApplyItems();
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>The <see cref="BrowseCardViewModel"/>s to show.</summary>
    public object? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    /// <summary>Rows per column of the sideways-scrolling shelf.</summary>
    public int RowCount
    {
        get => (int)GetValue(RowCountProperty);
        set => SetValue(RowCountProperty, value);
    }

    /// <summary>Wrap every button to the page width instead of scrolling sideways.</summary>
    public bool WrapsItems
    {
        get => (bool)GetValue(WrapsItemsProperty);
        set => SetValue(WrapsItemsProperty, value);
    }

    public bool ShowMoreButton
    {
        get => (bool)GetValue(ShowMoreButtonProperty);
        set => SetValue(ShowMoreButtonProperty, value);
    }

    public event EventHandler<BrowseCardViewModel>? CardClicked;
    public event EventHandler? MoreClicked;

    private static void OnItemsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var shelf = (CategoryShelfControl)d;
        if (e.Property == ItemsSourceProperty)
        {
            // A shelf recycled by the page's ItemsRepeater for another row starts at its first item,
            // not where the previous row was scrolled to.
            shelf.ShelfScrollViewer?.ChangeView(0, null, null, disableAnimation: true);
        }

        shelf.ApplyItems();
    }

    /// <summary>Gives the items to the layout in use only, so the hidden one creates no buttons.</summary>
    private void ApplyItems()
    {
        ShelfLayout.Rows = RowCount;
        ShelfRepeater.ItemsSource = WrapsItems ? null : ItemsSource;
        GridRepeater.ItemsSource = WrapsItems ? ItemsSource : null;
        _shelfNavigation.Reset();
        _gridNavigation.Reset();
        UpdateScrollButtons();
    }

    private void ShelfScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateScrollButtons();

    private void ShelfScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => UpdateScrollButtons();

    private void UpdateScrollButtons()
        => ShelfScrollButtons.Update(
            ShelfScrollViewer,
            ScrollLeftButton,
            ScrollRightButton,
            _shelfNavigation,
            isScrollable: !WrapsItems);

    /// <summary>Moves by as many whole columns as fit, so a column always starts at the left edge.</summary>
    private void ScrollByPage(int direction)
    {
        var column = ShelfLayout.ItemWidth + ShelfLayout.ColumnSpacing;
        var step = Math.Max(1.0, Math.Floor(ShelfScrollViewer.ViewportWidth / column)) * column;
        var target = Math.Clamp(
            ShelfScrollViewer.HorizontalOffset + (direction * step),
            0.0,
            ShelfScrollViewer.ScrollableWidth);
        ShelfScrollViewer.ChangeView(target, null, null, disableAnimation: false);
    }

    private void ScrollLeftButton_Click(object sender, RoutedEventArgs e) => ScrollByPage(-1);

    private void ScrollRightButton_Click(object sender, RoutedEventArgs e) => ScrollByPage(1);

    private void MoreButton_Click(object sender, RoutedEventArgs e) => MoreClicked?.Invoke(this, EventArgs.Empty);

    private void CategoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowseCardViewModel card })
        {
            CardClicked?.Invoke(this, card);
        }
    }
}
