using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Boombox.Controls;

/// <summary>
/// Vertical stack for an ItemsRepeater that creates every item. Used for page section lists
/// (Home, Explore, Search, ...): sections differ in height, and a virtualizing StackLayout
/// estimates the unrealized ones from the realized ones' average. Near the end of the scroll
/// that estimate flips as different sections are realized, the extent and clamped offset flip
/// with it, and WinUI ends the app with a layout cycle (0xC000027B). Section lists are short
/// and each section's own carousel still virtualizes, so creating them all costs little.
/// </summary>
public sealed partial class SectionStackLayout : NonVirtualizingLayout
{
    public double Spacing { get; set; } = 22;

    protected override Size MeasureOverride(NonVirtualizingLayoutContext context, Size availableSize)
    {
        double width = 0, height = 0;
        var visible = 0;
        foreach (var child in context.Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            if (child.Visibility != Visibility.Visible) continue;
            if (visible++ > 0) height += Spacing;
            height += child.DesiredSize.Height;
            width = Math.Max(width, child.DesiredSize.Width);
        }

        return new Size(double.IsInfinity(availableSize.Width) ? width : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(NonVirtualizingLayoutContext context, Size finalSize)
    {
        double y = 0;
        var visible = 0;
        foreach (var child in context.Children)
        {
            if (child.Visibility != Visibility.Visible)
            {
                child.Arrange(new Rect(0, 0, 0, 0));
                continue;
            }

            if (visible++ > 0) y += Spacing;
            child.Arrange(new Rect(0, y, finalSize.Width, child.DesiredSize.Height));
            y += child.DesiredSize.Height;
        }

        return finalSize;
    }
}
