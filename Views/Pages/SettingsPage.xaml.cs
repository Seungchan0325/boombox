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
        // async void: an exception escaping it ends the app, so report it in the page's status bar.
        try
        {
            ViewModel.LoadAudioDevices();
            await Task.WhenAll(
                ViewModel.LoadStartupStateAsync(),
                ViewModel.RefreshCacheUsageAsync());
        }
        catch (Exception ex)
        {
            ReportFailure(ex);
        }
    }

    private async void ClearCacheButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is not { } xamlRoot)
        {
            return;
        }

        try
        {
            var dialog = new ContentDialog
            {
                Title = Loc.Get("SmartCache_ClearTitle"),
                Content = new TextBlock { Text = Loc.Get("SmartCache_ClearMessage"), TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = Loc.Get("SmartCache_ClearConfirm"),
                CloseButtonText = Loc.Get("SmartCache_ClearCancel"),
                DefaultButton = ContentDialogButton.Close
            };

            if (await DialogHost.ShowAsync(dialog, xamlRoot) == ContentDialogResult.Primary)
            {
                await ViewModel.ClearCacheAsync();
            }
        }
        catch (Exception ex)
        {
            ReportFailure(ex);
        }
    }

    private void ReportFailure(Exception ex)
    {
        DiagLog.Write("Settings", $"Settings action failed: {ex.Message}");
        ViewModel.StatusMessage = ex.Message;
    }
}
