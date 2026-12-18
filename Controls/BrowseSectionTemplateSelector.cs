using Boombox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Controls;

/// <summary>
/// Picks exactly one shelf template per browse section so a section never
/// instantiates (and decodes artwork for) a collapsed alternate layout.
/// Use it as the ContentTemplateSelector of a ContentControl in the ItemsRepeater's item template, not as
/// its ItemTemplate: the repeater holds a selector where the GC can't see it, and the selector's templates
/// hold the recycled elements, whose event handlers then keep the closed page alive.
/// </summary>
public sealed partial class BrowseSectionTemplateSelector : DataTemplateSelector
{
    public DataTemplate? TrackListTemplate { get; set; }

    public DataTemplate? CarouselTemplate { get; set; }

    /// <summary>Mood / genre buttons. Optional: pages that never show them can leave it unset.</summary>
    public DataTemplate? CategoryTemplate { get; set; }

    /// <summary>Search results of any kind in one list. Optional, like CategoryTemplate.</summary>
    public DataTemplate? LooseRowsTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item)
        => item switch
        {
            BrowseSectionViewModel { IsLooseRows: true } when LooseRowsTemplate is not null => LooseRowsTemplate,
            BrowseSectionViewModel { IsTrackList: true } => TrackListTemplate,
            BrowseSectionViewModel { IsCategoryGrid: true } => CategoryTemplate ?? CarouselTemplate,
            _ => CarouselTemplate
        };

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container)
        => SelectTemplateCore(item);
}
