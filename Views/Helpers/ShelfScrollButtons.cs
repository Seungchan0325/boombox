using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Views.Helpers;

/// <summary>
/// Updates a shelf's previous and next buttons, and hides both when everything fits. Shelf headers
/// have a MinHeight, so hiding the buttons doesn't move or resize anything else.
/// </summary>
public static class ShelfScrollButtons
{
    public static void Update(
        ScrollViewer scrollViewer,
        Button previous,
        Button next,
        ShelfKeyboardNavigation navigation,
        bool isScrollable = true)
    {
        var offset = scrollViewer.HorizontalOffset;
        var maxOffset = scrollViewer.ScrollableWidth;
        var canScroll = isScrollable && maxOffset > 1.0;

        if (!canScroll)
        {
            // Before they are hidden or disabled, which would move focus out of the shelf.
            var focusState = previous.FocusState != FocusState.Unfocused ? previous.FocusState : next.FocusState;
            if (focusState != FocusState.Unfocused)
            {
                navigation.FocusCurrentItem(focusState);
            }
        }

        var visibility = canScroll ? Visibility.Visible : Visibility.Collapsed;
        previous.Visibility = visibility;
        next.Visibility = visibility;
        var previousEnabled = canScroll && offset > 1.0;
        var nextEnabled = canScroll && offset < maxOffset - 1.0;

        // A focused button that reaches the end would drop focus somewhere else on the page: hand it
        // to the other button first.
        if (canScroll && !nextEnabled && next.FocusState != FocusState.Unfocused)
        {
            previous.IsEnabled = true;
            previous.Focus(next.FocusState);
        }
        else if (canScroll && !previousEnabled && previous.FocusState != FocusState.Unfocused)
        {
            next.IsEnabled = true;
            next.Focus(previous.FocusState);
        }

        previous.IsEnabled = previousEnabled;
        next.IsEnabled = nextEnabled;
    }
}
