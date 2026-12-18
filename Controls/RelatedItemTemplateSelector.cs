using Boombox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Controls;

/// <summary>
/// Shows songs as the shared song row, and albums, artists and playlists as a plain row.
/// Not for ItemsRepeater.ItemTemplate, see <see cref="BrowseSectionTemplateSelector"/>.
/// </summary>
public sealed partial class RelatedItemTemplateSelector : DataTemplateSelector
{
    public DataTemplate? SongTemplate { get; set; }

    public DataTemplate? ItemTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item)
        => item is BrowseCardViewModel { TrackRow: not null } ? SongTemplate : ItemTemplate;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container)
        => SelectTemplateCore(item);
}
