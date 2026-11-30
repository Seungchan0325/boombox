using Boombox.Core;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Views.Pages;

public sealed partial class SettingsPage : Page
{
    public SettingsViewModel ViewModel { get; }

    public SettingsPage()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<SettingsViewModel>();
        InitializeComponent();
        Loaded += SettingsPage_Loaded;
    }

    private async void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        ViewModel.LoadAudioDevices();
        await Task.WhenAll(
            ViewModel.RefreshCodecCapabilityAsync(),
            ViewModel.LoadStartupStateAsync(),
            ViewModel.RefreshCacheUsageAsync());
    }

    private async void ClearCacheButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = Loc.Get("SmartCache_ClearTitle"),
            Content = new TextBlock { Text = Loc.Get("SmartCache_ClearMessage"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Loc.Get("SmartCache_ClearConfirm"),
            CloseButtonText = Loc.Get("SmartCache_ClearCancel"),
            DefaultButton = ContentDialogButton.Close
        };

        if (await DialogHost.ShowAsync(dialog, XamlRoot) == ContentDialogResult.Primary)
        {
            await ViewModel.ClearCacheAsync();
        }
    }
}
