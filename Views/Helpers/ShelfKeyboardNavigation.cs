using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace Boombox.Views.Helpers;

/// <summary>
/// Makes the items of a shelf one Tab stop, as in a ListView:
/// <list type="bullet">
/// <item>Tab enters on the last focused item (at first, the first one), and leaves the shelf from
/// anywhere in it.</item>
/// <item>Left and Right move between columns, Up and Down within one. At the top or bottom of a
/// column, XAML's own arrow navigation goes on to whatever is above or below.</item>
/// <item>F2 moves into an item's links and buttons, where Left and Right move between them, and
/// Esc or F2 goes back to the item.</item>
/// </list>
/// The repeaters must use TabFocusNavigation="Once", and so must the root panel of an item with more
/// than one Tab stop. "Once" only keeps Tab from moving on to the next item: it doesn't remember the
/// last one, and Shift+Tab would enter at the end of the last created item. After skipping a "Once"
/// element, XAML searches its parent without checking that one for "Once" too, so one "Once" element
/// can't be directly inside another.
/// </summary>
public sealed class ShelfKeyboardNavigation
{
    private readonly ItemsRepeater _repeater;
    private readonly Func<int> _rows;
    private readonly bool _hasColumnRepeaters;

    // A position, not an element: elements are recycled for other items.
    private (int Column, int Row) _lastFocused;

    private ShelfKeyboardNavigation(ItemsRepeater repeater, Func<int> rows, bool hasColumnRepeaters)
    {
        _repeater = repeater;
        _rows = rows;
        _hasColumnRepeaters = hasColumnRepeaters;
    }

    /// <summary>For a repeater of items, in columns of <paramref name="rows"/> (default 1).</summary>
    public static ShelfKeyboardNavigation Attach(UIElement host, ItemsRepeater repeater, Func<int>? rows = null)
        => AttachTo(host, new ShelfKeyboardNavigation(repeater, rows ?? (static () => 1), hasColumnRepeaters: false));

    /// <summary>For a repeater of columns, each a panel that holds a repeater of items.</summary>
    public static ShelfKeyboardNavigation AttachToColumns(UIElement host, ItemsRepeater columns)
        => AttachTo(host, new ShelfKeyboardNavigation(columns, static () => 1, hasColumnRepeaters: true));

    /// <summary>Starts from the first item again, for a new list of items.</summary>
    public void Reset() => _lastFocused = default;

    /// <summary>Focuses the item that Tab would enter on.</summary>
    public void FocusCurrentItem(FocusState focusState) => FocusTarget(FirstFocusable(EntryItem()), focusState);

    private static ShelfKeyboardNavigation AttachTo(UIElement host, ShelfKeyboardNavigation navigation)
    {
        // Preview: during KeyDown, the repeaters' own arrow navigation would come first.
        host.PreviewKeyDown += navigation.OnPreviewKeyDown;
        host.GettingFocus += navigation.OnGettingFocus;
        host.GotFocus += navigation.OnGotFocus;
        return navigation;
    }

    private void OnGotFocus(object sender, RoutedEventArgs e)
    {
        if (Locate(e.OriginalSource as DependencyObject) is { } location)
        {
            _lastFocused = (location.Column, location.Row);
        }
    }

    private void OnGettingFocus(UIElement sender, GettingFocusEventArgs e)
    {
        // Only Tab and the arrow keys: clicks, code and screen readers choose their own target.
        if (e.Direction == FocusNavigationDirection.None ||
            Locate(e.OldFocusedElement) is not null ||
            Locate(e.NewFocusedElement) is not { } landed)
        {
            return;
        }

        var isTab = e.Direction is FocusNavigationDirection.Next or FocusNavigationDirection.Previous;
        var item = (isTab ? EntryItem() : null) ?? landed.Item;
        if (FirstFocusable(item) is { } target && !Equals(target, e.NewFocusedElement))
        {
            e.TrySetNewFocusedElement(target);
        }
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled ||
            _repeater.XamlRoot is not { } xamlRoot ||
            FocusManager.GetFocusedElement(xamlRoot) is not DependencyObject focused ||
            Locate(focused) is not { } location ||
            IsDown(VirtualKey.Control) ||
            IsDown(VirtualKey.Menu))
        {
            return;
        }

        var elements = FocusableElements(location.Item);
        var index = elements.IndexOf(focused);
        if (index < 0)
        {
            return;
        }

        if (e.Key == VirtualKey.Tab)
        {
            // XAML moves focus after this event, from the element that has it by then. From a link,
            // it would stop at the next link instead of leaving the shelf.
            if (index > 0)
            {
                FocusTarget(elements[0], FocusState.Keyboard);
            }

            return;
        }

        if (IsDown(VirtualKey.Shift))
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Left or VirtualKey.Right:
                var step = e.Key == VirtualKey.Left ? -1 : 1;
                FocusTarget(
                    index > 0
                        ? elements.ElementAtOrDefault(index + step)
                        : FirstFocusable(FindItem(location.Column + step, location.Row, clampRow: true, create: true)),
                    FocusState.Keyboard);

                // At the ends too, or XAML's arrow navigation could go to the item's own buttons.
                e.Handled = true;
                break;

            case VirtualKey.Up or VirtualKey.Down:
                var row = location.Row + (e.Key == VirtualKey.Up ? -1 : 1);
                if (FirstFocusable(FindItem(location.Column, row, clampRow: false, create: true)) is { } neighbor)
                {
                    FocusTarget(neighbor, FocusState.Keyboard);
                    e.Handled = true;
                }

                break;

            case VirtualKey.F2 when elements.Count > 1:
                FocusTarget(elements[index == 0 ? 1 : 0], FocusState.Keyboard);
                e.Handled = true;
                break;

            case VirtualKey.Escape when index > 0:
                FocusTarget(elements[0], FocusState.Keyboard);
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// The last focused item or, if it's gone, the first. Null when neither has an element: this
    /// also runs while focus is moving, when it isn't safe to create one.
    /// </summary>
    private UIElement? EntryItem()
        => FindItem(_lastFocused.Column, _lastFocused.Row, clampRow: true, create: false)
            ?? FindItem(0, 0, clampRow: false, create: false);

    private UIElement? FindItem(int column, int row, bool clampRow, bool create)
    {
        if (column < 0 || row < 0)
        {
            return null;
        }

        var items = _repeater;
        var start = 0;
        int count;
        if (_hasColumnRepeaters)
        {
            if (FindElement(_repeater, column, create) is not Panel panel ||
                panel.Children.OfType<ItemsRepeater>().FirstOrDefault() is not { } columnItems)
            {
                return null;
            }

            items = columnItems;
            count = CountOf(columnItems);
        }
        else
        {
            var rows = _rows();
            start = column * rows;
            count = Math.Min(rows, CountOf(_repeater) - start);
        }

        return count <= 0 || (row >= count && !clampRow)
            ? null
            : FindElement(items, start + Math.Min(row, count - 1), create);
    }

    private static UIElement? FindElement(ItemsRepeater repeater, int index, bool create)
    {
        if (index >= CountOf(repeater))
        {
            return null;
        }

        var element = repeater.TryGetElement(index);
        if (element is null && create)
        {
            // Too far out of view to have an element. A new one needs a layout pass before it can
            // get focus; focusing it then scrolls it into view.
            element = repeater.GetOrCreateElement(index);
            element.UpdateLayout();
        }

        return element;
    }

    private static int CountOf(ItemsRepeater repeater) => repeater.ItemsSourceView?.Count ?? 0;

    /// <summary>The item that contains an element, or null outside the items.</summary>
    private (UIElement Item, int Column, int Row)? Locate(DependencyObject? element)
    {
        UIElement? item = null;
        var row = 0;
        while (element is not null)
        {
            // Works for a focused Hyperlink too, which isn't a UIElement.
            var parent = VisualTreeHelper.GetParent(element);
            if (parent is ItemsRepeater repeater && element is UIElement child)
            {
                var index = repeater.GetElementIndex(child);
                if (index < 0)
                {
                    return null;
                }

                if (!Equals(repeater, _repeater))
                {
                    item = child;
                    row = index;
                }
                else if (_hasColumnRepeaters)
                {
                    return item is null ? null : (item, index, row);
                }
                else
                {
                    var rows = _rows();
                    return (child, index / rows, index % rows);
                }
            }

            element = parent;
        }

        return null;
    }

    private static DependencyObject? FirstFocusable(UIElement? item)
        => item is null ? null : FocusableElements(item).FirstOrDefault();

    /// <summary>An item's main button, then its links and other buttons, in visual tree order.</summary>
    private static List<DependencyObject> FocusableElements(UIElement item)
    {
        var elements = new List<DependencyObject>();
        Collect(item);
        return elements;

        void Collect(DependencyObject element)
        {
            switch (element)
            {
                case UIElement { Visibility: Visibility.Collapsed }:
                    return;

                case ButtonBase button:
                    if (button.IsEnabled && button.IsTabStop)
                    {
                        elements.Add(button);
                    }

                    return;

                case TextBlock textBlock:
                    elements.AddRange(textBlock.Inlines.OfType<Hyperlink>());
                    return;
            }

            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            {
                Collect(VisualTreeHelper.GetChild(element, i));
            }
        }
    }

    private static void FocusTarget(DependencyObject? target, FocusState focusState)
    {
        // Keyboard focus also scrolls the element into view.
        switch (target)
        {
            case Control control:
                control.Focus(focusState);
                break;
            case Hyperlink link:
                link.Focus(focusState);
                break;
        }
    }

    private static bool IsDown(VirtualKey key)
        => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
}
