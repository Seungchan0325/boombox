using System.Collections.Specialized;
using Boombox.ViewModels;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Boombox.Controls;

/// <summary>
/// Virtualizing card grid for pages that mix square and 16:9 cards: every card keeps its own
/// width, and rows wrap to the page width. UniformGridLayout gives every card the same width,
/// which would cut off the wide ones. The widths come from the items (BrowseCardViewModel), so
/// only the rows near the viewport are created. Keeps state: use one layout per ItemsRepeater.
/// </summary>
public sealed partial class CardFlowLayout : VirtualizingLayout
{
    // Same spacing as the Library grids.
    private const double ColumnSpacing = 16;
    private const double RowSpacing = 20;

    private List<int>? _rowStarts;
    private double _packedWidth;
    private double _rowHeight;
    private int _firstRow;
    private int _lastRow = -1;

    protected override void OnItemsChangedCore(VirtualizingLayoutContext context, object source, NotifyCollectionChangedEventArgs args)
    {
        _rowStarts = null;
        base.OnItemsChangedCore(context, source, args);
    }

    protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
    {
        var count = context.ItemCount;
        if (count == 0)
        {
            _rowStarts = null;
            return new Size(0, 0);
        }

        if (_rowStarts is null || _packedWidth != availableSize.Width)
        {
            _rowStarts = CardRows.Pack(
                Enumerable.Range(0, count).Select(i => CardWidth(context, i)),
                ColumnSpacing,
                availableSize.Width);
            _packedWidth = availableSize.Width;
        }

        if (_rowHeight <= 0)
        {
            MeasureRows(context, _rowStarts, 0, 0);
        }

        // Always at least one row, also before the viewport is known.
        var lastIndex = _rowStarts.Count - 1;
        var rowStep = _rowHeight + RowSpacing;
        var viewport = context.RealizationRect;
        _firstRow = (int)Math.Clamp(Math.Floor(viewport.Top / rowStep), 0, lastIndex);
        _lastRow = (int)Math.Clamp(Math.Ceiling(viewport.Bottom / rowStep) - 1, _firstRow, lastIndex);
        MeasureRows(context, _rowStarts, _firstRow, _lastRow);

        return new Size(availableSize.Width, (_rowStarts.Count * _rowHeight) + (lastIndex * RowSpacing));
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
    {
        if (_rowStarts is null)
        {
            return finalSize;
        }

        for (var row = _firstRow; row <= _lastRow; row++)
        {
            double x = 0;
            var end = RowEnd(context, _rowStarts, row);
            for (var i = _rowStarts[row]; i < end; i++)
            {
                var width = CardWidth(context, i);
                context.GetOrCreateElementAt(i).Arrange(new Rect(x, row * (_rowHeight + RowSpacing), width, _rowHeight));
                x += width + ColumnSpacing;
            }
        }

        return finalSize;
    }

    /// <summary>Every row gets the height of the tallest card so far (titles in some scripts are a little taller).</summary>
    private void MeasureRows(VirtualizingLayoutContext context, List<int> rowStarts, int firstRow, int lastRow)
    {
        var end = RowEnd(context, rowStarts, lastRow);
        for (var i = rowStarts[firstRow]; i < end; i++)
        {
            var card = context.GetOrCreateElementAt(i);
            card.Measure(new Size(CardWidth(context, i), double.PositiveInfinity));
            _rowHeight = Math.Max(_rowHeight, card.DesiredSize.Height);
        }
    }

    private static int RowEnd(VirtualizingLayoutContext context, List<int> rowStarts, int row)
        => row + 1 < rowStarts.Count ? rowStarts[row + 1] : context.ItemCount;

    private static double CardWidth(VirtualizingLayoutContext context, int index)
        => ((BrowseCardViewModel)context.GetItemAt(index)).ArtworkWidth;
}
