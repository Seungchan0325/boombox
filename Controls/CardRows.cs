namespace Boombox.Controls;

/// <summary>Splits cards of different widths into rows (see CardFlowLayout).</summary>
public static class CardRows
{
    /// <summary>Index of the first card in each row.</summary>
    public static List<int> Pack(IEnumerable<double> cardWidths, double spacing, double availableWidth)
    {
        var rowStarts = new List<int>();
        var index = 0;
        double rowWidth = 0;
        foreach (var width in cardWidths)
        {
            // Half a pixel of slack: layout rounding must not move the last card to a new row.
            if (index == 0 || rowWidth + spacing + width > availableWidth + 0.5)
            {
                rowStarts.Add(index);
                rowWidth = width;
            }
            else
            {
                rowWidth += spacing + width;
            }

            index++;
        }

        return rowStarts;
    }
}
