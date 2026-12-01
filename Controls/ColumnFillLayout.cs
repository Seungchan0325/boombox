using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Boombox.Controls;

/// <summary>
/// Same-size items in columns, each filled top to bottom before the next one starts.
/// Every item is created: a virtualizing UniformGridLayout inside a sideways-scrolling shelf
/// shows only its first item while the shelf is just peeking into the page. Use it for short
/// lists of light items. Rows grow to the tallest item, so larger text isn't cut off.
/// </summary>
public sealed partial class ColumnFillLayout : NonVirtualizingLayout
{
    private int _rows = 1;
    private double _rowHeight;

    /// <summary>Rows per column.</summary>
    public int Rows
    {
        get => _rows;
        set
        {
            var rows = Math.Max(1, value);
            if (_rows != rows)
            {
                _rows = rows;
                InvalidateMeasure();
            }
        }
    }

    public double ItemWidth { get; set; } = 196;

    public double MinItemHeight { get; set; } = 56;

    public double ColumnSpacing { get; set; } = 12;

    public double RowSpacing { get; set; } = 8;

    protected override Size MeasureOverride(NonVirtualizingLayoutContext context, Size availableSize)
    {
        var count = context.Children.Count;
        if (count == 0)
        {
            return new Size(0, 0);
        }

        _rowHeight = MinItemHeight;
        foreach (var child in context.Children)
        {
            child.Measure(new Size(ItemWidth, double.PositiveInfinity));
            _rowHeight = Math.Max(_rowHeight, child.DesiredSize.Height);
        }

        var columns = (count + Rows - 1) / Rows;

        // A short list doesn't leave empty rows under it.
        var usedRows = Math.Min(Rows, count);
        return new Size(
            (columns * ItemWidth) + ((columns - 1) * ColumnSpacing),
            (usedRows * _rowHeight) + ((usedRows - 1) * RowSpacing));
    }

    protected override Size ArrangeOverride(NonVirtualizingLayoutContext context, Size finalSize)
    {
        for (var i = 0; i < context.Children.Count; i++)
        {
            context.Children[i].Arrange(new Rect(
                (i / Rows) * (ItemWidth + ColumnSpacing),
                (i % Rows) * (_rowHeight + RowSpacing),
                ItemWidth,
                _rowHeight));
        }

        return finalSize;
    }
}
