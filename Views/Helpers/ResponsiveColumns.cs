using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Views.Helpers;

/// <summary>
/// Stacks a two-column Grid into one column when the Grid's own width drops below a
/// threshold. Keyed on the Grid's available width (not the window's), so it reacts to
/// the side panels as well as to window resizes.
/// </summary>
/// <example>
/// <code>&lt;Grid helpers:ResponsiveColumns.StackBelowWidth="840" ColumnSpacing="18"&gt;</code>
/// Children in column 1 move to row 1 of column 0 while stacked.
/// </example>
public static class ResponsiveColumns
{
    private sealed class State
    {
        public required GridLength[] Columns;
        public required double[] MinWidths;
        public required double[] MaxWidths;
        public required double ColumnSpacing;
        public bool? IsStacked;
    }

    // Kept on the Grid itself. A ConditionalWeakTable is keyed on the managed wrapper, which can be
    // collected while the Grid is still on screen; the state would then be captured again from the
    // stacked widths, and the Grid could never go back to two columns.
    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State",
        typeof(object),
        typeof(ResponsiveColumns),
        new PropertyMetadata(null));

    public static readonly DependencyProperty StackBelowWidthProperty = DependencyProperty.RegisterAttached(
        "StackBelowWidth",
        typeof(double),
        typeof(ResponsiveColumns),
        new PropertyMetadata(0d, OnStackBelowWidthChanged));

    public static double GetStackBelowWidth(Grid grid) => (double)grid.GetValue(StackBelowWidthProperty);

    public static void SetStackBelowWidth(Grid grid, double value) => grid.SetValue(StackBelowWidthProperty, value);

    private static void OnStackBelowWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Grid grid)
        {
            return;
        }

        grid.SizeChanged -= Grid_SizeChanged;
        if ((double)e.NewValue > 0)
        {
            grid.SizeChanged += Grid_SizeChanged;
            Apply(grid, grid.ActualWidth);
        }
    }

    private static void Grid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Grid grid)
        {
            Apply(grid, e.NewSize.Width);
        }
    }

    private static void Apply(Grid grid, double width)
    {
        if (width <= 0 || grid.ColumnDefinitions.Count < 2)
        {
            return;
        }

        if (grid.GetValue(StateProperty) is not State state)
        {
            state = new State
            {
                Columns = grid.ColumnDefinitions.Select(c => c.Width).ToArray(),
                MinWidths = grid.ColumnDefinitions.Select(c => c.MinWidth).ToArray(),
                MaxWidths = grid.ColumnDefinitions.Select(c => c.MaxWidth).ToArray(),
                ColumnSpacing = grid.ColumnSpacing
            };
            grid.SetValue(StateProperty, state);
        }

        var stack = width < GetStackBelowWidth(grid);
        if (state.IsStacked == stack)
        {
            return;
        }

        state.IsStacked = stack;

        while (grid.RowDefinitions.Count < 2)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        if (stack)
        {
            // Stacked, the first column takes the whole width, whatever bounds it has side by side.
            foreach (var column in grid.ColumnDefinitions)
            {
                column.MinWidth = 0;
                column.MaxWidth = double.PositiveInfinity;
            }

            grid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            grid.ColumnDefinitions[1].Width = new GridLength(0);
            grid.ColumnSpacing = 0;
            grid.RowSpacing = state.ColumnSpacing;
        }
        else
        {
            for (var i = 0; i < state.Columns.Length; i++)
            {
                grid.ColumnDefinitions[i].Width = state.Columns[i];
                grid.ColumnDefinitions[i].MinWidth = state.MinWidths[i];
                grid.ColumnDefinitions[i].MaxWidth = state.MaxWidths[i];
            }

            grid.ColumnSpacing = state.ColumnSpacing;
            grid.RowSpacing = 0;
        }

        foreach (var child in grid.Children.OfType<FrameworkElement>())
        {
            // Remember each child's authored column the first time we move it.
            if (child.ReadLocalValue(AuthoredColumnProperty) == DependencyProperty.UnsetValue)
            {
                child.SetValue(AuthoredColumnProperty, Grid.GetColumn(child));
            }

            var authored = (int)child.GetValue(AuthoredColumnProperty);
            if (authored != 1)
            {
                continue;
            }

            Grid.SetColumn(child, stack ? 0 : 1);
            Grid.SetRow(child, stack ? 1 : 0);
        }
    }

    private static readonly DependencyProperty AuthoredColumnProperty = DependencyProperty.RegisterAttached(
        "AuthoredColumn",
        typeof(int),
        typeof(ResponsiveColumns),
        new PropertyMetadata(0));
}
