using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Boombox.Controls;

/// <summary>
/// <see cref="WrapRowPanel"/> for an ItemsRepeater. For short lists such as filter chips: every
/// item is created, and all of them can be reached without scrolling sideways.
/// </summary>
public sealed partial class WrapRowLayout : NonVirtualizingLayout
{
    private const double Spacing = 8;

    protected override Size MeasureOverride(NonVirtualizingLayoutContext context, Size availableSize)
    {
        foreach (var child in context.Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        }

        return WrapRowPanel.Layout(context.Children, Spacing, Spacing, availableSize.Width, arrange: false);
    }

    protected override Size ArrangeOverride(NonVirtualizingLayoutContext context, Size finalSize)
    {
        WrapRowPanel.Layout(context.Children, Spacing, Spacing, finalSize.Width, arrange: true);
        return finalSize;
    }
}
