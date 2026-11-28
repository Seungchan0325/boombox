using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Boombox.Views.Pages;

public sealed partial class HomePage : Page
{
    public HomeViewModel ViewModel { get; }

    public HomePage()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<HomeViewModel>();
        InitializeComponent();

        Loaded += HomePage_Loaded;
        Unloaded += HomePage_Unloaded;
    }

    private async void HomePage_Loaded(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnsureLoadedAsync();
    }

    private void HomePage_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.Detach();
    }

    private async void MoodChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MoodChipViewModel mood })
        {
            await ViewModel.SelectMoodAsync(mood);
        }
    }

    private async void TrackCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItemViewModel item })
        {
            await ViewModel.PlayTrackAsync(item.Track);
        }
    }

    private void TrackCard_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TrackItemViewModel item } element)
        {
            var flyout = TrackContextMenuBuilder.Build(item, XamlRoot);
            flyout.ShowAt(element, e.GetPosition(element));
            e.Handled = true;
        }
    }

    private void BrowseCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowseCardViewModel card })
        {
            ViewModel.OpenCard(card);
        }
    }
}
