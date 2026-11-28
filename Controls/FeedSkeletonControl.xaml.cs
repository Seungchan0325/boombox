using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace Boombox.Controls;

public enum SkeletonLayout
{
    /// <summary>Mood chips, a card carousel and a 4-row track-list carousel (Home, Explore).</summary>
    Feed,

    /// <summary>A vertical list of numbered track rows (liked songs, album / playlist tracks, top songs).</summary>
    TrackList,

    /// <summary>Two rows of square cards (library playlists, albums, artists).</summary>
    CardGrid
}

/// <summary>
/// Skeleton placeholder shown while a page loads for the first time, shaped like the real content
/// for the chosen <see cref="Layout"/>. It pulses while visible (skipped when the user turned
/// animations off) and stops animating when collapsed or unloaded.
/// </summary>
public sealed partial class FeedSkeletonControl : UserControl
{
    public static readonly DependencyProperty LayoutProperty = DependencyProperty.Register(
        nameof(Layout),
        typeof(SkeletonLayout),
        typeof(FeedSkeletonControl),
        new PropertyMetadata(SkeletonLayout.Feed, (d, _) => ((FeedSkeletonControl)d).BuildBlocks()));

    private static readonly double[] ChipWidths = [72, 96, 64, 80, 72, 88, 64];

    private Storyboard? _pulse;

    public FeedSkeletonControl()
    {
        InitializeComponent();
        BuildBlocks();

        Loaded += (_, _) => UpdatePulse();
        Unloaded += (_, _) => StopPulse();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdatePulse());
    }

    public SkeletonLayout Layout
    {
        get => (SkeletonLayout)GetValue(LayoutProperty);
        set => SetValue(LayoutProperty, value);
    }

    private void BuildBlocks()
    {
        SkeletonRoot.Children.Clear();
        switch (Layout)
        {
            case SkeletonLayout.Feed:
                SkeletonRoot.Children.Add(ChipsRow());
                SkeletonRoot.Children.Add(Section(160, CardsRow()));
                SkeletonRoot.Children.Add(Section(120, TrackColumns()));
                break;

            case SkeletonLayout.TrackList:
                var list = new StackPanel { Spacing = 4 };
                for (var i = 0; i < 8; i++)
                {
                    list.Children.Add(TrackRow(includeIndex: true));
                }

                SkeletonRoot.Children.Add(list);
                break;

            case SkeletonLayout.CardGrid:
                SkeletonRoot.Children.Add(CardsRow());
                SkeletonRoot.Children.Add(CardsRow());
                break;
        }
    }

    private StackPanel ChipsRow()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var width in ChipWidths)
        {
            row.Children.Add(Block(width, 32, 16));
        }

        return row;
    }

    private StackPanel Section(double titleWidth, UIElement content)
    {
        var section = new StackPanel { Spacing = 12 };
        section.Children.Add(Block(titleWidth, 24, 4));
        section.Children.Add(content);
        return section;
    }

    /// <summary>Card carousel row: 160px artwork + title + subtitle, like CarouselShelfControl.</summary>
    private StackPanel CardsRow()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        for (var i = 0; i < 8; i++)
        {
            var card = new StackPanel { Spacing = 8 };
            card.Children.Add(Block(160, 160, 6));
            card.Children.Add(Block(136, 16, 4));
            card.Children.Add(Block(96, 14, 4));
            row.Children.Add(card);
        }

        return row;
    }

    /// <summary>Three 4-row columns, like TrackListCarouselControl.</summary>
    private StackPanel TrackColumns()
    {
        var columns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        for (var column = 0; column < 3; column++)
        {
            var rows = new StackPanel { Width = 396, Spacing = 4 };
            for (var row = 0; row < 4; row++)
            {
                rows.Children.Add(TrackRow(includeIndex: false));
            }

            columns.Children.Add(rows);
        }

        return columns;
    }

    private Grid TrackRow(bool includeIndex)
    {
        var line = new Grid { Height = 64, Padding = new Thickness(8, 0, 8, 0), ColumnSpacing = 14 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (includeIndex)
        {
            var index = Block(16, 14, 4);
            index.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(index);
        }

        // Without an index column, start at column 0 so there's no extra column gap.
        var first = includeIndex ? 1 : 0;
        var art = Block(48, 48, 4);
        art.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(art, first);
        line.Children.Add(art);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 6 };
        text.Children.Add(Block(220, 14, 4));
        text.Children.Add(Block(140, 12, 4));
        Grid.SetColumn(text, first + 1);
        Grid.SetColumnSpan(text, includeIndex ? 1 : 2);
        line.Children.Add(text);

        return line;
    }

    private Border Block(double width, double height, double radius) => new()
    {
        Width = width,
        Height = height,
        CornerRadius = new CornerRadius(radius),
        Style = (Style)Resources["SkeletonBlockStyle"]
    };

    private void UpdatePulse()
    {
        if (Visibility == Visibility.Visible && IsLoaded && new UISettings().AnimationsEnabled)
        {
            StartPulse();
        }
        else
        {
            StopPulse();
        }
    }

    private void StartPulse()
    {
        if (_pulse is not null)
        {
            return;
        }

        var animation = new DoubleAnimation
        {
            From = 1.0,
            To = 0.45,
            Duration = TimeSpan.FromMilliseconds(900),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(animation, SkeletonRoot);
        Storyboard.SetTargetProperty(animation, nameof(Opacity));

        _pulse = new Storyboard();
        _pulse.Children.Add(animation);
        _pulse.Begin();
    }

    private void StopPulse()
    {
        _pulse?.Stop();
        _pulse = null;
        SkeletonRoot.Opacity = 1.0;
    }
}
