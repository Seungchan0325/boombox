using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Boombox.Views.Helpers;

/// <summary>
/// Shows named "hover chrome" elements inside a templated item (hover background, play overlay,
/// secondary buttons) while the pointer is over the item or keyboard focus is inside it.
/// Wire the item root's PointerEntered/PointerExited/PointerCanceled/PointerCaptureLost and
/// GotFocus/LostFocus events to the matching methods, and call <see cref="Reset"/> from the
/// ItemsRepeater's ElementClearing so recycled elements don't keep stale chrome.
/// </summary>
public sealed class HoverChromeTracker
{
    private readonly string[] _elementNames;
    private readonly string[] _hiddenOnHoverNames;
    private readonly HashSet<FrameworkElement> _pointerOverItems = [];

    public HoverChromeTracker(params string[] elementNames)
        : this(elementNames, [])
    {
    }

    /// <param name="shownOnHover">Elements shown only while hovered/focused.</param>
    /// <param name="hiddenOnHover">Elements hidden while hovered/focused (e.g. a status overlay
    /// that would otherwise stack under the hover overlay).</param>
    public HoverChromeTracker(string[] shownOnHover, string[] hiddenOnHover)
    {
        _elementNames = shownOnHover;
        _hiddenOnHoverNames = hiddenOnHover;
    }

    public void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement item)
        {
            _pointerOverItems.Add(item);
            Update(item);
        }
    }

    public void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement item)
        {
            _pointerOverItems.Remove(item);
            Update(item);
        }
    }

    public void OnGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement item)
        {
            Update(item);
        }
    }

    public void OnLostFocus(object sender, RoutedEventArgs e)
    {
        // Focus may be moving to another element inside the same item (e.g. card -> ⋮);
        // re-evaluate once the newly focused element is settled.
        if (sender is FrameworkElement item)
        {
            item.DispatcherQueue?.TryEnqueue(() => Update(item));
        }
    }

    public void Reset(UIElement element)
    {
        if (element is FrameworkElement item)
        {
            _pointerOverItems.Remove(item);
            SetChromeVisible(item, false);
        }
    }

    private void Update(FrameworkElement item)
    {
        SetChromeVisible(item, _pointerOverItems.Contains(item) || IsFocusWithin(item));
    }

    private void SetChromeVisible(FrameworkElement item, bool isVisible)
    {
        var visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        foreach (var name in _elementNames)
        {
            if (item.FindName(name) is UIElement element)
            {
                element.Visibility = visibility;
            }
        }

        var inverse = isVisible ? Visibility.Collapsed : Visibility.Visible;
        foreach (var name in _hiddenOnHoverNames)
        {
            if (item.FindName(name) is UIElement element)
            {
                element.Visibility = inverse;
            }
        }
    }

    private static bool IsFocusWithin(FrameworkElement item)
    {
        if (item.XamlRoot is null)
        {
            return false;
        }

        for (var element = FocusManager.GetFocusedElement(item.XamlRoot) as DependencyObject;
             element is not null;
             element = VisualTreeHelper.GetParent(element))
        {
            if (ReferenceEquals(element, item))
            {
                return true;
            }
        }

        return false;
    }
}
