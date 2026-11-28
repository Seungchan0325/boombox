using Boombox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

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
}
