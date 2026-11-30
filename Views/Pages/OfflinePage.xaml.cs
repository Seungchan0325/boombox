using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Views.Pages;

public sealed partial class OfflinePage : Page
{
    public OfflineViewModel ViewModel { get; }

    public OfflinePage()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<OfflineViewModel>();
        InitializeComponent();
        Loaded += (_, _) => ViewModel.Attach();
        Unloaded += (_, _) => ViewModel.Detach();
    }

    private void Collection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: OfflineCollectionItemViewModel item })
        {
            ViewModel.ToggleCollection(item);
        }
    }

    private async void RemoveCollection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: OfflineCollectionItemViewModel item })
        {
            await OfflineActions.RemoveCollectionAsync(item.BrowseId, item.Title, XamlRoot);
        }
    }

    private async void TrackRow_TrackClicked(object? sender, TrackItemViewModel row)
    {
        if (sender is FrameworkElement { Tag: OfflineTrackItemViewModel item })
        {
            await ViewModel.PlayTrackAsync(item);
        }
    }

    private async void TrackRow_ActionClicked(object? sender, TrackItemViewModel row)
        => await OfflineActions.RemoveTrackAsync(row.VideoId, row.Title);
}
