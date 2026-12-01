using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Boombox.Controls;

/// <summary>
/// Children side by side at their own width, continuing on a new row when they don't fit, so
/// no button is cut off in a narrow window. Hidden children take no space.
/// </summary>
public sealed partial class WrapRowPanel : Panel
{
    public double ColumnSpacing { get; set; } = 8;

    public double RowSpacing { get; set; } = 8;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        }

        return Layout(Children, ColumnSpacing, RowSpacing, availableSize.Width, arrange: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(Children, ColumnSpacing, RowSpacing, finalSize.Width, arrange: true);
        return finalSize;
    }

    internal static Size Layout(
        IEnumerable<UIElement> children,
        double columnSpacing,
        double rowSpacing,
        double width,
        bool arrange)
    {
        double y = 0, usedWidth = 0;
        var row = new List<UIElement>();
        double rowWidth = 0, rowHeight = 0;

        foreach (var child in children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            var size = child.DesiredSize;

            // Half a pixel of slack: layout rounding must not move the last button to a new row.
            if (row.Count > 0 && rowWidth + columnSpacing + size.Width > width + 0.5)
            {
                FinishRow();
                y += rowHeight + rowSpacing;
                row.Clear();
                rowWidth = 0;
                rowHeight = 0;
            }

            rowWidth += (row.Count > 0 ? columnSpacing : 0) + size.Width;
            rowHeight = Math.Max(rowHeight, size.Height);
            row.Add(child);
        }

        FinishRow();
        return new Size(usedWidth, y + rowHeight);

        void FinishRow()
        {
            usedWidth = Math.Max(usedWidth, rowWidth);
            if (!arrange)
            {
                return;
            }

            double x = 0;
            foreach (var child in row)
            {
                // The full row height, so each child's VerticalAlignment applies within the row.
                child.Arrange(new Rect(x, y, child.DesiredSize.Width, rowHeight));
                x += child.DesiredSize.Width + columnSpacing;
            }
        }
    }
}
