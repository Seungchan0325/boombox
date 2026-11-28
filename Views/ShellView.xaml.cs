using System.ComponentModel;
using Boombox.ViewModels;
using Boombox.Views.Pages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Boombox.Views;

public sealed record SearchNavigationRequest(string Query, bool AutoPlayFirst = false);

public sealed partial class ShellView : UserControl
{
    private bool _suppressSelectionChanged;
    private bool _suppressSelectorBarChange;

    public ShellViewModel ViewModel { get; }
    public PlayerBarViewModel PlayerBar => ViewModel.PlayerBar;
    public TitleBar ViewTitleBar => ShellTitleBar;

    public ShellView()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<ShellViewModel>();
        InitializeComponent();

        ViewModel.NavigationRequested += OnNavigationRequested;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        NavFrame.Navigate(typeof(HomePage));
    }

    public void LaunchInitialPlayQuery(string query)
    {
        ViewModel.SearchQuery = query;
        NavFrame.Navigate(typeof(SearchPage), new SearchNavigationRequest(query, AutoPlayFirst: true));
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(ShellViewModel.RightPanelTab), StringComparison.Ordinal))
        {
            _suppressSelectorBarChange = true;
            try
            {
                RightPanelSelectorBar.SelectedItem = string.Equals(ViewModel.RightPanelTab, "queue", StringComparison.Ordinal)
                    ? QueueSelectorItem
                    : LyricsSelectorItem;
            }
            finally
            {
                _suppressSelectorBarChange = false;
            }
        }
    }

    private void RightPanelSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressSelectorBarChange)
        {
            return;
        }

        if (sender.SelectedItem is SelectorBarItem { Tag: string tab })
        {
            ViewModel.RightPanelTab = tab;
        }
    }

    private void ShellTitleBar_PaneToggleRequested(TitleBar sender, object args)
    {
        NavView.IsPaneOpen = !NavView.IsPaneOpen;
    }

    private void ShellTitleBar_BackRequested(TitleBar sender, object args)
    {
        if (NavFrame.CanGoBack)
        {
            NavFrame.GoBack();
        }
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressSelectionChanged)
        {
            return;
        }

        if (args.IsSettingsSelected)
        {
            NavigateByTag("settings", null);
            return;
        }

        if (args.SelectedItem is NavigationViewItem { Tag: string tag })
        {
            NavigateByTag(tag, null);
        }
    }

    private void OnNavigationRequested(object? sender, (string PageTag, object? Parameter) e)
    {
        NavigateByTag(e.PageTag, e.Parameter);
    }

    private void NavigateByTag(string tag, object? parameter)
    {
        switch (tag)
        {
            case "home":
                if (NavFrame.CurrentSourcePageType != typeof(HomePage))
                {
                    NavFrame.Navigate(typeof(HomePage));
                }
                break;

            case "explore":
                if (NavFrame.CurrentSourcePageType != typeof(ExplorePage))
                {
                    NavFrame.Navigate(typeof(ExplorePage));
                }
                break;

            case "library":
            case "liked":
                if (NavFrame.CurrentSourcePageType != typeof(LibraryPage))
                {
                    NavFrame.Navigate(typeof(LibraryPage));
                }
                break;

            case "offline":
                if (NavFrame.CurrentSourcePageType != typeof(OfflinePage))
                {
                    NavFrame.Navigate(typeof(OfflinePage));
                }
                break;

            case "settings":
                if (NavFrame.CurrentSourcePageType != typeof(SettingsPage))
                {
                    NavFrame.Navigate(typeof(SettingsPage));
                }
                break;

            case "search":
                var query = parameter as string ?? ViewModel.SearchQuery;
                NavFrame.Navigate(typeof(SearchPage), new SearchNavigationRequest(query, AutoPlayFirst: false));
                break;
        }
    }

    private void NavFrame_Navigated(object sender, NavigationEventArgs e)
    {
        _suppressSelectionChanged = true;
        try
        {
            if (e.SourcePageType == typeof(HomePage))
            {
                NavView.SelectedItem = NavHomeItem;
            }
            else if (e.SourcePageType == typeof(ExplorePage))
            {
                NavView.SelectedItem = NavExploreItem;
            }
            else if (e.SourcePageType == typeof(LibraryPage))
            {
                NavView.SelectedItem = NavLibraryItem;
            }
            else if (e.SourcePageType == typeof(OfflinePage))
            {
                NavView.SelectedItem = NavOfflineItem;
            }
            else if (e.SourcePageType == typeof(SettingsPage))
            {
                NavView.SelectedItem = NavView.SettingsItem;
            }
            else if (e.SourcePageType == typeof(SearchPage))
            {
                NavView.SelectedItem = null;
            }
        }
        finally
        {
            _suppressSelectionChanged = false;
        }
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            _ = ViewModel.UpdateSearchSuggestionsAsync(sender.Text);
        }
    }

    private void SearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is string suggestion)
        {
            sender.Text = suggestion;
        }
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var query = args.ChosenSuggestion as string ?? args.QueryText;
        ViewModel.SubmitSearch(query);
    }
}
