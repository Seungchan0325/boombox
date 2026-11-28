using Boombox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Boombox.Views.Pages;

public sealed partial class ExplorePage : Page
{
    public ExploreViewModel ViewModel { get; }

    public ExplorePage()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<ExploreViewModel>();
        InitializeComponent();
        Unloaded += ExplorePage_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is BrowseCategoryNavigationArgs args)
        {
            _ = ViewModel.LoadAsync(args.BrowseId, args.BrowseParams, args.Title);
        }
        else
        {
            _ = ViewModel.LoadAsync();
        }
    }

    private void ExplorePage_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.Detach();
    }

    private void BrowseCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowseCardViewModel card })
        {
            ViewModel.OpenCard(card);
        }
    }
}
