using System.ComponentModel;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Boombox.Views.Pages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace Boombox.Views;

public sealed record SearchNavigationRequest(string Query, bool AutoPlayFirst = false);

public sealed partial class ShellView : UserControl
{
    private const string DynamicPlaylistTagPrefix = "playlist:";

    private readonly List<NavigationViewItem> _dynamicPlaylistItems = [];
    private bool _suppressSelectionChanged;
    private bool _suppressSelectorBarChange;

    public ShellViewModel ViewModel { get; }
    public PlayerBarViewModel PlayerBar => ViewModel.PlayerBar;
    public QueueViewModel Queue => ViewModel.Queue;
    public TitleBar ViewTitleBar => ShellTitleBar;

    public ShellView()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<ShellViewModel>();
        InitializeComponent();

        ViewModel.NavigationRequested += OnNavigationRequested;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.PlaylistsUpdated += OnPlaylistsUpdated;

        Loaded += ShellView_Loaded;
        AddBackNavigationAccelerators();
        NavFrame.Navigate(typeof(HomePage));
    }

    /// <summary>
    /// Keyboard back navigation, matching Windows conventions: Alt+Left and the dedicated
    /// Back (browser back) key go to the previous page, same as the title bar back button.
    /// </summary>
    private void AddBackNavigationAccelerators()
    {
        var altLeft = new KeyboardAccelerator { Key = VirtualKey.Left, Modifiers = VirtualKeyModifiers.Menu };
        var backKey = new KeyboardAccelerator { Key = VirtualKey.GoBack };
        foreach (var accelerator in new[] { altLeft, backKey })
        {
            accelerator.Invoked += (_, args) => args.Handled = TryGoBack();
            KeyboardAccelerators.Add(accelerator);
        }

        // Accelerators on the root control would otherwise show a key-tip tooltip.
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
    }

    private bool TryGoBack()
    {
        if (!NavFrame.CanGoBack)
        {
            return false;
        }

        NavFrame.GoBack();
        return true;
    }

    /// <summary>
    /// Detaches this shell from the singleton view models before it is thrown away on sign-out,
    /// so the next account gets a fresh shell (navigation, back stack, pages) and this instance
    /// stops reacting to view-model changes.
    /// </summary>
    public void Teardown()
    {
        ViewModel.NavigationRequested -= OnNavigationRequested;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PlaylistsUpdated -= OnPlaylistsUpdated;
        Loaded -= ShellView_Loaded;
        Bindings.StopTracking();
        NavFrame.BackStack.Clear();
        NavFrame.Content = null;
    }

    // A Button inside a Flyout doesn't close it; close the account menu once an item is chosen.
    private void AccountMenuItem_Click(object sender, RoutedEventArgs e) => AccountFlyout.Hide();

    private async void ShellView_Loaded(object sender, RoutedEventArgs e)
    {
        await ViewModel.InitializeShellDataAsync();
    }

    public void LaunchInitialPlayQuery(string query)
    {
        ViewModel.SearchQuery = query;
        NavFrame.Navigate(typeof(SearchPage), new SearchNavigationRequest(query, AutoPlayFirst: true));
    }

    private void OnPlaylistsUpdated(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RebuildSidebarPlaylists);
    }

    private void RebuildSidebarPlaylists()
    {
        foreach (var existing in _dynamicPlaylistItems)
        {
            NavView.MenuItems.Remove(existing);
        }

        _dynamicPlaylistItems.Clear();

        foreach (var pl in ViewModel.UserPlaylists.Take(20))
        {
            var navItem = new NavigationViewItem
            {
                Content = pl.Title,
                Tag = $"{DynamicPlaylistTagPrefix}{pl.PlaylistId}",
                Icon = new FontIcon { Glyph = "\uE90B" }
            };
            ToolTipService.SetToolTip(navItem, pl.Title);
            NavView.MenuItems.Add(navItem);
            _dynamicPlaylistItems.Add(navItem);
        }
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

    private void ShellTitleBar_BackRequested(TitleBar sender, object args) => TryGoBack();

    private async void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is NavigationViewItem { Tag: "create_playlist" })
        {
            await ShowCreatePlaylistDialogAsync();
        }
    }

    private async Task ShowCreatePlaylistDialogAsync()
    {
        if (XamlRoot is null)
        {
            return;
        }

        var result = await TrackContextMenuBuilder.ShowPlaylistDialogAsync(
            XamlRoot,
            dialogTitle: "새 재생목록 만들기",
            primaryButtonText: "만들기");

        if (result is { } created)
        {
            var newId = await ViewModel.CreatePlaylistAsync(created.Title, created.Description, created.Privacy);
            if (!string.IsNullOrWhiteSpace(newId))
            {
                ViewModel.OpenCollection($"VL{newId}", created.Title);
            }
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
            if (tag == "create_playlist")
            {
                return;
            }

            NavigateByTag(tag, null);
        }
    }

    private void OnNavigationRequested(object? sender, (string PageTag, object? Parameter) e)
    {
        NavigateByTag(e.PageTag, e.Parameter);
    }

    private void NavigateByTag(string tag, object? parameter)
    {
        if (tag.StartsWith(DynamicPlaylistTagPrefix, StringComparison.Ordinal))
        {
            var pureId = tag[DynamicPlaylistTagPrefix.Length..];
            var title = ViewModel.UserPlaylists.FirstOrDefault(p => string.Equals(p.PlaylistId, pureId, StringComparison.Ordinal))?.Title;
            NavFrame.Navigate(typeof(CollectionDetailPage), new CollectionNavigationArgs($"VL{pureId}", title));
            return;
        }

        switch (tag)
        {
            case "home":
                if (NavFrame.CurrentSourcePageType != typeof(HomePage))
                {
                    NavFrame.Navigate(typeof(HomePage));
                }
                break;

            case "explore":
                NavFrame.Navigate(typeof(ExplorePage));
                break;

            case "category":
                NavFrame.Navigate(typeof(ExplorePage), parameter);
                break;

            case "library":
                if (NavFrame.CurrentSourcePageType != typeof(LibraryPage))
                {
                    NavFrame.Navigate(typeof(LibraryPage));
                }
                break;

            case "liked":
                NavFrame.Navigate(typeof(CollectionDetailPage), new CollectionNavigationArgs("VLLM", "좋아요 표시한 음악"));
                break;

            case "collection":
                NavFrame.Navigate(typeof(CollectionDetailPage), parameter);
                break;

            case "artist":
                NavFrame.Navigate(typeof(ArtistDetailPage), parameter);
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
            else if (e.SourcePageType == typeof(CollectionDetailPage) && e.Parameter is CollectionNavigationArgs colArgs)
            {
                if (string.Equals(colArgs.BrowseId, "VLLM", StringComparison.OrdinalIgnoreCase))
                {
                    NavView.SelectedItem = NavLikedItem;
                }
                else
                {
                    var pureId = colArgs.BrowseId.StartsWith("VL", StringComparison.Ordinal)
                        ? colArgs.BrowseId[2..]
                        : colArgs.BrowseId;
                    var matching = _dynamicPlaylistItems.FirstOrDefault(
                        i => string.Equals(i.Tag as string, $"{DynamicPlaylistTagPrefix}{pureId}", StringComparison.Ordinal));
                    NavView.SelectedItem = matching;
                }
            }
            else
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

    /// <summary>Queue handlers are async void; report failures instead of letting them end the app.</summary>
    private async Task RunQueueActionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ViewModel.ShowBanner(InfoBarSeverity.Error, "대기열 오류", ex.Message);
        }
    }

    private async void QueueListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is QueueItemViewModel item)
        {
            await RunQueueActionAsync(() => Queue.PlayItemAsync(item));
        }
    }

    private async void QueueRemoveItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: QueueItemViewModel item })
        {
            await RunQueueActionAsync(() => Queue.RemoveItemAsync(item));
        }
    }

    private async void QueueListView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        if (Queue.IsSuppressingSync || args.Items.Count == 0)
        {
            return;
        }

        if (args.Items[0] is QueueItemViewModel moved)
        {
            var newIndex = Queue.Items.IndexOf(moved);
            if (newIndex >= 0 && newIndex != moved.QueueIndex)
            {
                await RunQueueActionAsync(() => Queue.CommitReorderFromUiAsync(moved, newIndex));
            }
        }
    }
}
