using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace Boombox.Views.Helpers;

/// <summary>
/// Shows a context menu from ContextRequested, which fires for right-click, touch press-and-hold,
/// Shift+F10 and the Menu key (RightTapped covers only pointer input).
/// </summary>
public static class ContextMenuPlacement
{
    public static void ShowFor(MenuFlyout flyout, FrameworkElement target, ContextRequestedEventArgs e)
    {
        if (e.TryGetPosition(target, out var point))
        {
            flyout.ShowAt(target, point);
        }
        else
        {
            // Keyboard request: no pointer position, anchor to the element.
            flyout.ShowAt(target, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
        }

        e.Handled = true;
    }
}
