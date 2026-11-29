using Boombox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Controls;

/// <summary>
/// Picks exactly one shelf template per browse section so a section never
/// instantiates (and decodes artwork for) a collapsed alternate layout.
/// </summary>
public sealed partial class BrowseSectionTemplateSelector : DataTemplateSelector
{
    public DataTemplate? TrackListTemplate { get; set; }

    public DataTemplate? CarouselTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item)
        => item is BrowseSectionViewModel { IsTrackList: true } ? TrackListTemplate : CarouselTemplate;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container)
        => SelectTemplateCore(item);
}
