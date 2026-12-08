using System.ComponentModel;
using Boombox.Core;
using Boombox.Integration;
using Boombox.ViewModels;
using Boombox.Views.Helpers;
using Boombox.Views.Pages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace Boombox.Views;

public sealed partial class ShellView : UserControl
{
    private const string DynamicPlaylistTagPrefix = "playlist:";
    private const double SearchBoxMaxWidth = 440;
    private const double RightPanelWidth = 356;

    // With less room than this beside it, the right panel goes over the page. It must stay below
    // about 398, so that the panel is still beside the page where the navigation pane opens (1008 DIPs).
    private const double MinPageWidthBesidePanel = 380;

    private static readonly TimeSpan ScrollRestoreTimeout = TimeSpan.FromSeconds(4);

    private readonly List<NavigationViewItem> _dynamicPlaylistItems = [];
    private readonly NavigationStateStore _navigationStore;
    private readonly PointerEventHandler _mouseNavigationHandler;
    private bool _suppressSelectionChanged;
    private bool _suppressSelectorBarChange;
    private bool _isPointerOverQueue;
    private bool _isRightPanelOverlayMode;
    private bool _isRightPanelOverPage;
    private Control? _focusBeforeRightPanel;
    private FrameworkElement? _searchBoxArea;
    private object? _currentNavigationParameter;
    private bool _isTornDown;

    // RestoreScrollOffset's pending LayoutUpdated handler, detached by Teardown.
    private Action? _cancelScrollRestore;
    private ColumnDefinition? _titleBarInsetColumn;
    private long _titleBarInsetCallbackToken;
    private SizeChangedEventHandler? _searchBoxAreaSizeChanged;
    private Grid? _titleBarRoot;
    private readonly TitleBarClickAreas _clickAreas;

    public ShellViewModel ViewModel { get; }
    public PlayerBarViewModel PlayerBar => ViewModel.PlayerBar;
    public QueueViewModel Queue => ViewModel.Queue;
    public RelatedViewModel Related { get; }
    public TitleBar ViewTitleBar => ShellTitleBar;

    public ShellView()
    {
        _mouseNavigationHandler = OnMouseNavigationButtonPressed;
        var services = App.CurrentApp.Services;
        ViewModel = services.GetRequiredService<ShellViewModel>();
        Related = services.GetRequiredService<RelatedViewModel>();
        _navigationStore = services.GetRequiredService<NavigationStateStore>();
        InitializeComponent();

        ViewModel.NavigationRequested += OnNavigationRequested;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.PlaylistsUpdated += OnPlaylistsUpdated;
        Queue.CurrentItemChanged += OnQueueCurrentItemChanged;
        ViewModel.SearchSuggestions.CollectionChanged += SearchSuggestions_CollectionChanged;

        Loaded += ShellView_Loaded;
        _clickAreas = new TitleBarClickAreas(ShellTitleBar, GetTitleBarControls);
        ShellTitleBar.Loaded += ShellTitleBar_Loaded;
        AddBackNavigationAccelerators();
        NavFrame.Navigated += (_, _) => CloseRightPanelOverPage();
        SyncRightPanelSelector();
        if (ViewModel.IsNowPlayingExpanded)
        {
            // Rebuilt after a tray unload while it was open.
            OpenNowPlaying(animate: false);
        }

        AddHandler(PointerPressedEvent, _mouseNavigationHandler, handledEventsToo: true);

        if (ViewModel.UserPlaylists.Count > 0)
        {
            // Rebuilt after a tray unload: the playlists are already loaded, no update event will come.
            RebuildSidebarPlaylists();
        }

        if (_navigationStore.Take() is { } snapshot)
        {
            RestoreNavigation(snapshot);
        }
        else
        {
            NavFrame.Navigate(typeof(HomePage));
        }
    }

    private void ShellTitleBar_Loaded(object sender, RoutedEventArgs e)
    {
        FixTitleBarInset();
        UpdateClickAreas();
    }

    /// <summary>
    /// TitleBar (Windows App SDK 2.7) reserves room for the window buttons using their width in
    /// physical pixels as if it were DIPs. Above 100% scaling that leaves a gap which pushes the
    /// account photo away from the buttons. Converts the width, also whenever TitleBar sets it again;
    /// a correct width is left alone.
    /// </summary>
    private void FixTitleBarInset()
    {
        if (_titleBarInsetColumn is null &&
            FindDescendant<Grid>(ShellTitleBar) is { ColumnDefinitions: { Count: > 0 } columns })
        {
            _titleBarInsetColumn = columns[^1];
            _titleBarInsetCallbackToken = _titleBarInsetColumn.RegisterPropertyChangedCallback(
                ColumnDefinition.WidthProperty,
                (_, _) => FixTitleBarInset());
        }

        if (_titleBarInsetColumn is not { Width.IsAbsolute: true } column ||
            XamlRoot is null ||
            App.CurrentApp.MainWindow is not { IsClosed: false } window)
        {
            return;
        }

        var inset = window.AppWindow.TitleBar.RightInset / XamlRoot.RasterizationScale;
        if (inset > 0 && column.Width.Value > inset + 0.5)
        {
            column.Width = new GridLength(inset);
        }
    }

    private void SearchBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (VisualTreeHelper.GetParent(SearchBox) is FrameworkElement presenter &&
            VisualTreeHelper.GetParent(presenter) is FrameworkElement area &&
            !ReferenceEquals(area, _searchBoxArea))
        {
            DetachSearchBoxArea();
            _searchBoxArea = area;
            _searchBoxAreaSizeChanged = (_, _) => FitSearchBox(presenter, area);
            area.SizeChanged += _searchBoxAreaSizeChanged;
            FitSearchBox(presenter, area);
        }
    }

    private void DetachSearchBoxArea()
    {
        if (_searchBoxArea is not null && _searchBoxAreaSizeChanged is not null)
        {
            _searchBoxArea.SizeChanged -= _searchBoxAreaSizeChanged;
        }

        _searchBoxArea = null;
        _searchBoxAreaSizeChanged = null;
    }

    /// <summary>
    /// TitleBar gives its content only the width it asks for, and cuts off what doesn't fit. It
    /// switches to its compact layout (no title) once the content fills the area, so the box must
    /// take all of a narrow area: stretching it, or leaving a gap, would keep the title there. The
    /// area's width doesn't depend on the box. The compact layout adds the margin.
    /// </summary>
    private void FitSearchBox(FrameworkElement presenter, FrameworkElement area)
        => SearchBox.Width = Math.Clamp(area.ActualWidth - presenter.Margin.Left - presenter.Margin.Right, 0, SearchBoxMaxWidth);

    /// <summary>The now-playing view covers the title bar and sets its own click areas.</summary>
    private void UpdateClickAreas()
    {
        if (!_isTornDown && !ViewModel.IsNowPlayingExpanded && App.CurrentApp.MainWindow is { IsClosed: false } window)
        {
            _clickAreas.Start(window.AppWindow.Id);
        }
        else
        {
            _clickAreas.Stop();
        }
    }

    private IEnumerable<FrameworkElement?> GetTitleBarControls()
    {
        // TitleBar creates these two only once they're needed.
        _titleBarRoot ??= FindDescendant<Grid>(ShellTitleBar);
        yield return _titleBarRoot?.FindName("PART_BackButton") as FrameworkElement;
        yield return _titleBarRoot?.FindName("PART_PaneToggleButton") as FrameworkElement;
        yield return SearchBox;
        yield return AccountButton;
    }

    /// <summary>Saves page, back stack and scroll offset before the Stage 2 tray unload.</summary>
    public void CaptureNavigationState()
    {
        var current = new NavigationEntrySnapshot(
            NavFrame.CurrentSourcePageType ?? typeof(HomePage),
            _currentNavigationParameter);
        var backStack = NavFrame.BackStack.Select(e => new NavigationEntrySnapshot(e.SourcePageType, e.Parameter));
        var offset = FindPageScrollViewer()?.VerticalOffset ?? 0;
        _navigationStore.Save(current, backStack, offset);
    }

    /// <summary>
    /// Detaches this view from the singleton view models so it (and every page, image and bitmap
    /// under it) can be collected once it leaves the tree.
    /// </summary>
    public void Teardown()
    {
        if (_isTornDown)
        {
            return;
        }

        _isTornDown = true;
        _clickAreas.Stop();
        ViewModel.NavigationRequested -= OnNavigationRequested;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PlaylistsUpdated -= OnPlaylistsUpdated;
        Queue.CurrentItemChanged -= OnQueueCurrentItemChanged;
        ViewModel.SearchSuggestions.CollectionChanged -= SearchSuggestions_CollectionChanged;
        Loaded -= ShellView_Loaded;
        RemoveHandler(PointerPressedEvent, _mouseNavigationHandler);

        // Handlers on the title bar's template parts would keep this view reachable from them.
        if (_titleBarInsetColumn is not null)
        {
            _titleBarInsetColumn.UnregisterPropertyChangedCallback(ColumnDefinition.WidthProperty, _titleBarInsetCallbackToken);
            _titleBarInsetColumn = null;
        }

        // A scroll restore still waiting for the page's feed would keep this view alive until it gives up.
        Interlocked.Exchange(ref _cancelScrollRestore, null)?.Invoke();

        DetachSearchBoxArea();
        _titleBarRoot = null;
        DetachTitleBar();

        BottomPlayerBar.ReleaseBindings();
        Bindings.StopTracking();
        QueueListView.ItemsSource = null;
        NavFrame.BackStack.Clear();
        NavFrame.Content = null;
    }

    /// <summary>
    /// The TitleBar stays alive after the shell leaves the window, and with it everything it
    /// holds: its content, their handlers and through them this view. Empty it and take it out.
    /// </summary>
    private void DetachTitleBar()
    {
        ShellTitleBar.Loaded -= ShellTitleBar_Loaded;
        ShellTitleBar.BackRequested -= ShellTitleBar_BackRequested;
        ShellTitleBar.PaneToggleRequested -= ShellTitleBar_PaneToggleRequested;

        // First, while it is still in the window: TitleBar never revokes its icon's window handler
        // itself, and each property change below can drop the source it needs to revoke it.
        TitleBarIcon.Release(ShellTitleBar);
        ShellTitleBar.Content = null;
        ShellTitleBar.RightHeader = null;
        ShellTitleBar.LeftHeader = null;
        if (VisualTreeHelper.GetParent(ShellTitleBar) is Panel panel)
        {
            panel.Children.Remove(ShellTitleBar);
        }
    }

    private void RestoreNavigation(NavigationSnapshot snapshot)
    {
        if (!NavFrame.Navigate(snapshot.Current.PageType, snapshot.Current.Parameter))
        {
            NavFrame.Navigate(typeof(HomePage));
            return;
        }

        foreach (var entry in snapshot.BackStack)
        {
            NavFrame.BackStack.Add(new PageStackEntry(entry.PageType, entry.Parameter, null));
        }

        if (snapshot.VerticalOffset > 0 && NavFrame.Content is FrameworkElement page)
        {
            RestoreScrollOffset(page, snapshot.VerticalOffset);
        }
    }

    /// <summary>
    /// Pages load their feed asynchronously (from the feed cache after an unload), so retry the
    /// scroll on layout passes until the content is tall enough, or give up after a few seconds.
    /// </summary>
    private void RestoreScrollOffset(FrameworkElement page, double offset)
    {
        var deadline = DateTimeOffset.UtcNow + ScrollRestoreTimeout;
        EventHandler<object>? onLayout = null;
        onLayout = (_, _) =>
        {
            var scroller = FindPageScrollViewer();
            var done = DateTimeOffset.UtcNow > deadline;
            if (scroller is not null && scroller.ScrollableHeight >= offset - 1)
            {
                scroller.ChangeView(null, offset, null, disableAnimation: true);
                done = true;
            }

            if (done)
            {
                page.LayoutUpdated -= onLayout;
                _cancelScrollRestore = null;
            }
        };
        page.LayoutUpdated += onLayout;
        _cancelScrollRestore = () => page.LayoutUpdated -= onLayout;
    }

    private ScrollViewer? FindPageScrollViewer()
        => NavFrame.Content is DependencyObject root ? FindDescendant<ScrollViewer>(root) : null;

    private static T? FindDescendant<T>(DependencyObject root)
        where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node is T match && !ReferenceEquals(node, root))
            {
                return match;
            }

            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                queue.Enqueue(VisualTreeHelper.GetChild(node, i));
            }
        }

        return null;
    }

    /// <summary>
    /// Keyboard back/forward navigation, matching Windows conventions: Alt+Left and the dedicated
    /// Back (browser back) key go to the previous page, same as the title bar back button; Alt+Right
    /// and the Forward key go forward again, same as the mouse forward button.
    /// </summary>
    private void AddBackNavigationAccelerators()
    {
        var backKey = new KeyboardAccelerator { Key = VirtualKey.GoBack };
        backKey.Invoked += (_, args) => args.Handled = TryGoBack();
        KeyboardAccelerators.Add(backKey);

        var forwardKey = new KeyboardAccelerator { Key = VirtualKey.GoForward };
        forwardKey.Invoked += (_, args) => args.Handled = TryGoForward();
        KeyboardAccelerators.Add(forwardKey);

        // Alt+Left / Alt+Right are taken before the focused control sees them: an accelerator only
        // runs for an unhandled key, and lists, chips, sliders and the shelves handle the arrows
        // (Alt+Right on a filter chip moved to the next chip instead of going forward).
        PreviewKeyDown += OnPreviewNavigationKeyDown;

        var escape = new KeyboardAccelerator { Key = VirtualKey.Escape };
        escape.Invoked += (_, args) => args.Handled = TryLeaveFullScreen() || TryCloseNowPlaying() || TryCloseTopOverlay();
        KeyboardAccelerators.Add(escape);

        var fullScreen = new KeyboardAccelerator { Key = VirtualKey.F11 };
        fullScreen.Invoked += (_, args) => args.Handled = TryToggleFullScreen();
        KeyboardAccelerators.Add(fullScreen);

        // Accelerators on the root control would otherwise show a key-tip tooltip.
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
    }

    /// <summary>
    /// Mouse side buttons, as in File Explorer and browsers: XButton1 (back) and XButton2 (forward).
    /// Registered with handledEventsToo so it also works over lists, scroll viewers and buttons,
    /// which mark pointer presses handled.
    /// </summary>
    private void OnMouseNavigationButtonPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
        {
            return;
        }

        var properties = e.GetCurrentPoint(this).Properties;
        if (properties.IsXButton1Pressed)
        {
            e.Handled = TryGoBack() || e.Handled;
        }
        else if (properties.IsXButton2Pressed)
        {
            e.Handled = TryGoForward() || e.Handled;
        }
    }

    private void OnPreviewNavigationKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Left or VirtualKey.Right) ||
            !IsKeyDown(VirtualKey.Menu) || IsKeyDown(VirtualKey.Control) || IsKeyDown(VirtualKey.Shift))
        {
            return;
        }

        e.Handled = e.Key == VirtualKey.Left ? TryGoBack() : TryGoForward();
    }

    private static bool IsKeyDown(VirtualKey key)
        => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private bool TryGoForward()
    {
        if (!NavFrame.CanGoForward)
        {
            return false;
        }

        // The page it goes to must be visible.
        TryCloseNowPlaying();
        NavFrame.GoForward();
        return true;
    }

    private bool TryLeaveFullScreen()
    {
        if (!ViewModel.IsNowPlayingExpanded || App.CurrentApp.MainWindow is not { IsFullScreen: true } window)
        {
            return false;
        }

        window.SetNowPlayingFullScreen(false);
        return true;
    }

    /// <summary>Only the now-playing view has a full-screen mode.</summary>
    private bool TryToggleFullScreen()
    {
        if (!ViewModel.IsNowPlayingExpanded || App.CurrentApp.MainWindow is not { } window)
        {
            return false;
        }

        window.SetNowPlayingFullScreen(!window.IsFullScreen);
        return true;
    }

    private bool TryCloseNowPlaying()
    {
        if (!ViewModel.IsNowPlayingExpanded)
        {
            return false;
        }

        ViewModel.IsNowPlayingExpanded = false;
        return true;
    }

    /// <summary>Esc while the right panel is over the page.</summary>
    private bool TryCloseTopOverlay()
    {
        // This can run before the focused control gets the key, so leave it to an open menu, dialog
        // or suggestion list. A tooltip doesn't use it.
        if (!_isRightPanelOverPage ||
            XamlRoot is null ||
            VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(static p => p.Child is not ToolTip))
        {
            return false;
        }

        // The open navigation pane is on top of the panel.
        if (NavView.IsPaneOpen && NavView.DisplayMode != NavigationViewDisplayMode.Expanded)
        {
            NavView.IsPaneOpen = false;
            return true;
        }

        CloseRightPanelOverPage();
        return true;
    }

    private bool TryGoBack()
    {
        if (TryCloseNowPlaying())
        {
            return true;
        }

        if (!NavFrame.CanGoBack)
        {
            return false;
        }

        NavFrame.GoBack();
        return true;
    }

    // A Button inside a Flyout doesn't close it; close the account menu once an item is chosen.
    private void AccountMenuItem_Click(object sender, RoutedEventArgs e) => AccountFlyout.Hide();

    private async void ShellView_Loaded(object sender, RoutedEventArgs e)
    {
        // Rebuilt after a tray unload with the queue already open.
        ScrollQueueToCurrentWhenReady();
        try
        {
            await ViewModel.InitializeShellDataAsync();
        }
        catch (Exception ex)
        {
            // async void: an escaping exception ends the app. The shell works without the restored queue.
            Boombox.Core.DiagLog.Write("Shell", $"Shell data initialization failed: {ex}");
        }
    }

    public void LaunchInitialPlayQuery(string query)
    {
        ViewModel.SearchQuery = query;
        NavFrame.Navigate(typeof(SearchPage), new SearchNavigationRequest(query, AutoPlayFirst: true));
    }

    private void OnPlaylistsUpdated(object? sender, EventArgs e)
    {
        // Raised off the UI thread; the shell may be torn down (tray / mini player unload) before
        // the queued rebuild runs, and its NavView must not be touched then.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isTornDown)
            {
                RebuildSidebarPlaylists();
            }
        });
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
            // Title over the owner / kind line (이승찬, 자동 재생목록, another author), as on YouTube Music.
            object content = pl.Title;
            if (!string.IsNullOrWhiteSpace(pl.Subtitle))
            {
                var lines = new StackPanel { Spacing = 0 };
                lines.Children.Add(new TextBlock { Text = pl.Title, TextTrimming = TextTrimming.CharacterEllipsis });
                lines.Children.Add(new TextBlock
                {
                    Text = pl.Subtitle,
                    Style = (Style)Resources["SidebarPlaylistSubtitleStyle"]
                });
                content = lines;
            }

            var navItem = new NavigationViewItem
            {
                Content = content,
                Tag = $"{DynamicPlaylistTagPrefix}{pl.PlaylistId}",
                Icon = new FontIcon { Glyph = "\uE90B" }
            };
            AutomationProperties.SetAutomationId(navItem, $"NavPlaylist_{pl.PlaylistId}");
            AutomationProperties.SetName(navItem, pl.Title);
            ToolTipService.SetToolTip(navItem, string.IsNullOrWhiteSpace(pl.Subtitle) ? pl.Title : $"{pl.Title}\n{pl.Subtitle}");
            NavView.MenuItems.Add(navItem);
            _dynamicPlaylistItems.Add(navItem);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(ShellViewModel.IsNowPlayingExpanded), StringComparison.Ordinal))
        {
            if (ViewModel.IsNowPlayingExpanded)
            {
                OpenNowPlaying(animate: true);
            }
            else
            {
                CloseNowPlaying();
            }

            return;
        }

        if (string.Equals(e.PropertyName, nameof(ShellViewModel.IsRightPanelOpen), StringComparison.Ordinal))
        {
            UpdateRightPanelOverPage();
        }

        if (string.Equals(e.PropertyName, nameof(ShellViewModel.RightPanelTab), StringComparison.Ordinal))
        {
            SyncRightPanelSelector();
        }

        if (string.Equals(e.PropertyName, nameof(ShellViewModel.IsQueuePanelActive), StringComparison.Ordinal))
        {
            _isPointerOverQueue = false;
            ScrollQueueToCurrentWhenReady();
        }
    }

    /// <summary>
    /// Grows the view out of the player bar, with the shell visible behind it until it's fully open.
    /// Also turns a closing view around.
    /// </summary>
    private void OpenNowPlaying(bool animate)
    {
        UpdateClickAreas();
        FindName(nameof(NowPlayingOverlay));
        if (animate)
        {
            NowPlayingOverlay.AnimateOpen(
                () => BottomPlayerBar.GetNowPlayingOrigin(NowPlayingOverlay),
                () => SetShellVisible(false));
        }
        else
        {
            SetShellVisible(false);
        }
    }

    private void CloseNowPlaying()
    {
        if (NowPlayingOverlay is not { } view)
        {
            return;
        }

        // Leaving full screen resizes the window, so there's no fixed place to shrink to.
        var window = App.CurrentApp.MainWindow;
        var animate = window is { IsFullScreen: false };

        SetShellVisible(true);
        UpdateLayout();
        view.AnimateClose(
            animate ? () => BottomPlayerBar.GetNowPlayingOrigin(view) : null,
            () => UnloadObject(view));
        UpdateClickAreas();
        window?.SetNowPlayingFullScreen(false);
        BottomPlayerBar.FocusExpandButton();
    }

    /// <summary>Hidden behind the open now-playing view, so it can't be reached with the keyboard.</summary>
    private void SetShellVisible(bool isVisible)
    {
        var visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        ShellTitleBar.Visibility = visibility;
        NavView.Visibility = visibility;
        BottomPlayerBar.Visibility = visibility;
    }

    /// <summary>
    /// The view model owns which right-panel tab is showing. The SelectorBar has no XAML default
    /// selection: one would be re-applied when the panel first appears and override the requested tab.
    /// </summary>
    private void SyncRightPanelSelector()
    {
        _suppressSelectorBarChange = true;
        try
        {
            RightPanelSelectorBar.SelectedItem = ViewModel.RightPanelTab switch
            {
                "queue" => QueueSelectorItem,
                "related" => RelatedSelectorItem,
                _ => LyricsSelectorItem
            };
        }
        finally
        {
            _suppressSelectorBarChange = false;
        }
    }

    /// <summary>
    /// Uses the content area's width, which already leaves out the navigation pane in each of its
    /// display modes. It doesn't depend on where the panel is, so this can't cause a layout loop.
    /// </summary>
    private void ContentHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var available = Math.Max(0, e.NewSize.Width - ContentHost.ColumnSpacing);
        var isOverlayMode = available - RightPanelWidth < MinPageWidthBesidePanel;
        RightPanelBorder.Width = Math.Min(RightPanelWidth, available);
        if (isOverlayMode == _isRightPanelOverlayMode)
        {
            return;
        }

        _isRightPanelOverlayMode = isOverlayMode;
        VisualStateManager.GoToState(this, isOverlayMode ? "RightPanelOverlay" : "RightPanelInline", false);
        UpdateRightPanelOverPage(isResize: true);
    }

    /// <summary>
    /// Shows or hides the scrim. Opening the panel over the page moves focus into it, and closing it
    /// moves focus back. A resize only moves focus out of the page the panel now covers.
    /// </summary>
    private void UpdateRightPanelOverPage(bool isResize = false)
    {
        var isOverPage = _isRightPanelOverlayMode && ViewModel.IsRightPanelOpen;
        if (isOverPage == _isRightPanelOverPage)
        {
            return;
        }

        _isRightPanelOverPage = isOverPage;
        RightPanelScrim.Visibility = UiFormat.BoolToVisibility(isOverPage);
        if (!isOverPage)
        {
            var returnTo = _focusBeforeRightPanel;
            _focusBeforeRightPanel = null;
            if (!isResize && IsFocusWithin(RightPanelBorder))
            {
                returnTo?.Focus(FocusState.Programmatic);
            }
        }
        else if (XamlRoot is not null && (!isResize || IsFocusWithin(PageSurface)))
        {
            _focusBeforeRightPanel = FocusManager.GetFocusedElement(XamlRoot) as Control;

            // Once the binding has shown the panel. Not the tabs: focus could change the selected one.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isRightPanelOverPage && !_isTornDown)
                {
                    RightPanelCloseButton.Focus(FocusState.Programmatic);
                }
            });
        }
    }

    /// <summary>Also after a navigation (e.g. from the related tab), so the new page can be seen.</summary>
    private void CloseRightPanelOverPage()
    {
        if (_isRightPanelOverPage)
        {
            ViewModel.IsRightPanelOpen = false;
        }
    }

    private void RightPanelScrim_Tapped(object sender, TappedRoutedEventArgs e) => CloseRightPanelOverPage();

    /// <summary>Keeps focus out of the page while the panel covers it.</summary>
    private void PageSurface_GettingFocus(UIElement sender, GettingFocusEventArgs args)
    {
        if (_isRightPanelOverPage && args.TrySetNewFocusedElement(RightPanelCloseButton))
        {
            args.Handled = true;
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
            return;
        }

        // Clicking the selected item doesn't raise SelectionChanged, but another page of its section
        // may be open. For other items both events come, in either order; the second one finds its
        // page already open (NavigateIfNew).
        if (args.IsSettingsInvoked)
        {
            NavigateByTag("settings", null);
        }
        else if (args.InvokedItemContainer is NavigationViewItem { Tag: string tag })
        {
            NavigateByTag(tag, null);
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
            dialogTitle: Loc.Get("Playlist_CreateTitle"),
            primaryButtonText: Loc.Get("Common_Create"));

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
        // e.g. an artist link in the now-playing view: show the page it opens.
        TryCloseNowPlaying();

        if (tag.StartsWith(DynamicPlaylistTagPrefix, StringComparison.Ordinal))
        {
            var pureId = tag[DynamicPlaylistTagPrefix.Length..];
            var title = ViewModel.UserPlaylists.FirstOrDefault(p => string.Equals(p.PlaylistId, pureId, StringComparison.Ordinal))?.Title;
            NavigateIfNew(typeof(CollectionDetailPage), new CollectionNavigationArgs($"VL{pureId}", title));
            return;
        }

        switch (tag)
        {
            case "home":
                NavigateIfNew(typeof(HomePage));
                break;

            case "category" when parameter is BrowseCategoryNavigationArgs { BrowseId: not BrowsePages.Explore } category:
                // The selected item is the section of the page that is still open.
                var openedFrom = (NavView.SelectedItem as NavigationViewItem)?.Tag switch
                {
                    "home" => AppSection.Home,
                    "explore" => AppSection.Explore,
                    "library" => AppSection.Library,
                    _ => AppSection.None
                };
                NavigateIfNew(typeof(ExplorePage), category with { OpenedFrom = openedFrom });
                break;

            case "explore":
            case "category":
                NavigateIfNew(typeof(ExplorePage));
                break;

            case "library":
                NavigateIfNew(typeof(LibraryPage));
                break;

            case "liked":
                NavigateIfNew(typeof(CollectionDetailPage), new CollectionNavigationArgs("VLLM", Loc.Get("Common_LikedMusic")));
                break;

            case "collection":
                NavigateIfNew(typeof(CollectionDetailPage), parameter);
                break;

            case "artist":
                NavigateIfNew(typeof(ArtistDetailPage), parameter);
                break;

            case "offline":
                NavigateIfNew(typeof(OfflinePage));
                break;

            case "settings":
                NavigateIfNew(typeof(SettingsPage));
                break;

            case "search":
                var query = parameter as string ?? ViewModel.SearchQuery;
                NavFrame.Navigate(typeof(SearchPage), new SearchNavigationRequest(query, AutoPlayFirst: false));
                break;
        }
    }

    /// <summary>Navigates unless that page is already open. Titles are only hints, so they aren't compared.</summary>
    private void NavigateIfNew(Type pageType, object? parameter = null)
    {
        var isOpen = NavFrame.CurrentSourcePageType == pageType && (parameter, _currentNavigationParameter) switch
        {
            (CollectionNavigationArgs next, CollectionNavigationArgs open) => next.BrowseId == open.BrowseId,
            (ArtistNavigationArgs next, ArtistNavigationArgs open) => next.BrowseId == open.BrowseId,
            (BrowseCategoryNavigationArgs next, BrowseCategoryNavigationArgs open) =>
                next.BrowseId == open.BrowseId && next.BrowseParams == open.BrowseParams,

            // ExplorePage without a parameter is the Explore root; with one it's another page.
            (null, _) => _currentNavigationParameter is not BrowseCategoryNavigationArgs,
            _ => false
        };

        if (!isOpen)
        {
            NavFrame.Navigate(pageType, parameter);
        }
    }

    private void NavFrame_Navigated(object sender, NavigationEventArgs e)
    {
        _currentNavigationParameter = e.Parameter;

        // Back to an older search: show its query, not the one typed last.
        if (SearchNavigationRequest.QueryForSearchBox(e.Parameter) is { } searchQuery &&
            !string.Equals(ViewModel.SearchQuery, searchQuery, StringComparison.Ordinal))
        {
            ViewModel.SearchQuery = searchQuery;
        }
        if (e.SourcePageType == typeof(CollectionDetailPage) && e.Parameter is CollectionNavigationArgs visited)
        {
            // Feeds the JumpList's "최근 재생목록" group.
            App.CurrentApp.Services.GetRequiredService<JumpListService>().RecordVisit(visited.BrowseId, visited.TitleHint);
        }

        // The only place that picks the selected item. Home must not have IsSelected="True" in XAML:
        // it would stay highlighted when a tray restore opens another page.
        _suppressSelectionChanged = true;
        try
        {
            if (e.SourcePageType == typeof(HomePage))
            {
                NavView.SelectedItem = NavHomeItem;
            }
            else if (e.SourcePageType == typeof(ExplorePage))
            {
                var category = e.Parameter as BrowseCategoryNavigationArgs;
                NavView.SelectedItem = BrowsePages.SectionOf(category?.BrowseId, category?.OpenedFrom ?? AppSection.None) switch
                {
                    AppSection.Home => NavHomeItem,
                    AppSection.Explore => NavExploreItem,
                    AppSection.Library => NavLibraryItem,
                    _ => null
                };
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
        // Keyboard highlight: show the search text, not the item type name.
        if (args.SelectedItem is SearchSuggestionItem { IsEntity: false } suggestion)
        {
            sender.Text = suggestion.Query;
        }
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        // Submitting closes the list; the view model also drops suggestions still on their way,
        // which would otherwise reopen it over the results (focus stays in the box).
        sender.IsSuggestionListOpen = false;
        if (args.ChosenSuggestion is SearchSuggestionItem suggestion)
        {
            ViewModel.OpenSuggestion(suggestion);
            return;
        }

        ViewModel.SubmitSearch(args.QueryText);
    }

    private void SearchSuggestions_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // Results arrive after the debounce; reopen the list if the box still has focus.
        if (ViewModel.SearchSuggestions.Count > 0 && IsSearchBoxFocused())
        {
            SearchBox.IsSuggestionListOpen = true;
        }
    }

    // Focus sits on the AutoSuggestBox's inner TextBox.
    private bool IsSearchBoxFocused() => IsFocusWithin(SearchBox);

    private bool IsFocusWithin(UIElement ancestor)
    {
        if (XamlRoot is null)
        {
            return false;
        }

        for (var element = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
             element is not null;
             element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
        {
            if (ReferenceEquals(element, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private void SearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        // Empty box: show recent searches, as the web player does.
        if (sender is AutoSuggestBox { Text.Length: 0 } box)
        {
            _ = ViewModel.UpdateSearchSuggestionsAsync(string.Empty);
            box.IsSuggestionListOpen = true;
        }
    }

    private async void RemoveHistorySuggestion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SearchSuggestionItem suggestion })
        {
            await ViewModel.RemoveHistorySuggestionAsync(suggestion);
        }
    }

    public static CornerRadius SuggestionArtworkRadius(bool isArtist) => new(isArtist ? 16 : 4);

    /// <summary>Queue handlers are async void; report failures instead of letting them end the app.</summary>
    private async Task RunQueueActionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ViewModel.ShowBanner(InfoBarSeverity.Error, Loc.Get("Queue_ErrorTitle"), ex.Message);
        }
    }

    private async void QueueListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is QueueItemViewModel item)
        {
            await RunQueueActionAsync(() => Queue.PlayItemAsync(item));
        }
    }

    private async void RelatedTrackList_TrackClicked(object? sender, TrackItemViewModel item)
        => await Related.PlayTrackAsync(item);

    private async void RelatedTrackList_PlayAllClicked(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseSectionViewModel section })
        {
            await Related.PlaySectionAsync(section);
        }
    }

    private void RelatedCarousel_CardClicked(object? sender, BrowseCardViewModel card) => Related.OpenCard(card);

    private void RelatedCarousel_MoreClicked(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { Tag: BrowseSectionViewModel section })
        {
            Related.OpenSectionMore(section);
        }
    }

    private async void QueueChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MoodChipViewModel chip })
        {
            await Queue.ApplyChipAsync(chip);
        }
    }

    private void OnQueueCurrentItemChanged(object? sender, EventArgs e)
    {
        // Don't move the list while it's being used.
        if (!_isPointerOverQueue && !(IsFocusInQueue(out var focusState) && focusState == FocusState.Keyboard))
        {
            ScrollQueueToCurrentWhenReady();
        }
    }

    /// <summary>Waits for the bindings to show the list and its new items.</summary>
    private void ScrollQueueToCurrentWhenReady()
        => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => ScrollQueueToCurrent());

    private void ScrollQueueToCurrent()
    {
        if (!_isTornDown && ViewModel.IsQueuePanelActive && Queue.CurrentItem is { } current)
        {
            QueueListView.UpdateLayout();
            QueueListView.ScrollIntoView(current, ScrollIntoViewAlignment.Leading);
        }
    }

    private bool IsFocusInQueue(out FocusState focusState)
    {
        focusState = FocusState.Unfocused;
        if (XamlRoot is null || FocusManager.GetFocusedElement(XamlRoot) is not Control focused)
        {
            return false;
        }

        focusState = focused.FocusState;
        DependencyObject? element = focused;
        while (element is not null && !ReferenceEquals(element, QueueListView))
        {
            element = VisualTreeHelper.GetParent(element);
        }

        return element is not null;
    }

    private void QueueListView_PointerEntered(object sender, PointerRoutedEventArgs e) => _isPointerOverQueue = true;

    private void QueueListView_PointerExited(object sender, PointerRoutedEventArgs e) => _isPointerOverQueue = false;

    private void QueueLocate_Click(object sender, RoutedEventArgs e) => ScrollQueueToCurrent();

    private async void QueueClear_Click(object sender, RoutedEventArgs e)
        => await RunQueueActionAsync(async () =>
        {
            var dialog = new ContentDialog
            {
                Title = Loc.Get("Queue_ClearTitle"),
                Content = new TextBlock
                {
                    Text = Loc.Format("Queue_ClearMessage", Queue.QueueCountText),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = Loc.Get("Queue_ClearConfirm"),
                CloseButtonText = Loc.Get("Queue_ClearCancel"),
                DefaultButton = ContentDialogButton.Close
            };

            if (await DialogHost.ShowAsync(dialog, XamlRoot) == ContentDialogResult.Primary)
            {
                await Queue.ClearQueueCommand.ExecuteAsync(null);
            }
        });

    private async void QueueListView_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Delete && FindQueueContainer(e.OriginalSource) is { } container &&
            QueueItemFromContainer(container) is { } item)
        {
            e.Handled = true;
            await RemoveQueueItemAsync(item);
        }
    }

    private async void QueueRow_RemoveClicked(object? sender, QueueItemViewModel item) => await RemoveQueueItemAsync(item);

    /// <summary>
    /// The queue row (item container) <paramref name="source"/> is in. Found by asking the list, not
    /// by type: under NativeAOT the ListViewItem comes back typed as a plain ContentControl, so an
    /// ancestor walk testing for that type never matched and Delete / Shift+F10 did nothing in Release
    /// builds.
    /// </summary>
    private static Control? FindQueueContainer(object source)
    {
        var element = source as DependencyObject;
        while (element is not null && ItemsControl.ItemsControlFromItemContainer(element) is null)
        {
            element = VisualTreeHelper.GetParent(element);
        }

        return element as Control;
    }

    /// <summary>The row's item, by index (no WinRT round trip of the view model).</summary>
    private QueueItemViewModel? QueueItemFromContainer(DependencyObject container)
    {
        var index = QueueListView.IndexFromContainer(container);
        return index >= 0 && index < Queue.Items.Count ? Queue.Items[index] : null;
    }

    /// <summary>Keeps focus in the list, on the song that takes the removed one's place.</summary>
    private async Task RemoveQueueItemAsync(QueueItemViewModel item)
    {
        var index = Queue.Items.IndexOf(item);
        var hadFocus = IsFocusInQueue(out var focusState);

        // The list updates right away; removing the current song then waits for the next one to open.
        var removal = RunQueueActionAsync(() => Queue.RemoveItemAsync(item));
        if (hadFocus && index >= 0 && Queue.Items.Count > 0)
        {
            var next = Queue.Items[Math.Min(index, Queue.Items.Count - 1)];
            QueueListView.ScrollIntoView(next);
            QueueListView.UpdateLayout();
            (QueueListView.ContainerFromIndex(Queue.Items.IndexOf(next)) as Control)?.Focus(focusState);
        }

        await removal;
    }

    /// <summary>On the list, not the rows: the keyboard raises this on the ListViewItem.</summary>
    private void QueueListView_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (FindQueueContainer(e.OriginalSource) is not { } element ||
            QueueItemFromContainer(element) is not { } item)
        {
            return;
        }

        var flyout = TrackContextMenuBuilder.Build(new TrackItemViewModel(item.Track, isPlaying: item.IsCurrent), XamlRoot);
        flyout.Items.Add(new MenuFlyoutSeparator());
        var remove = new MenuFlyoutItem { Text = Loc.Get("Queue_Remove"), Icon = new FontIcon { Glyph = "\uE711" } };
        remove.Click += async (_, _) => await RemoveQueueItemAsync(item);
        flyout.Items.Add(remove);
        ContextMenuPlacement.ShowFor(flyout, element, e);
    }

    /// <summary>"저장": a new playlist, or add the whole queue to one of your playlists.</summary>
    private void QueueSave_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor || Queue.VideoIds.Count == 0)
        {
            return;
        }

        var flyout = new MenuFlyout();
        var create = new MenuFlyoutItem { Text = Loc.Get("Playlist_New"), Icon = new FontIcon { Glyph = "\uE710" } };
        create.Click += async (_, _) => await SaveQueueAsNewPlaylistAsync();
        flyout.Items.Add(create);

        var owned = ViewModel.UserPlaylists.Where(static p => p.IsOwned).ToList();
        if (owned.Count > 0)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        foreach (var playlist in owned)
        {
            var item = new MenuFlyoutItem { Text = playlist.Title };
            item.Click += async (_, _) => await AddQueueToPlaylistAsync(playlist);
            flyout.Items.Add(item);
        }

        flyout.ShowAt(anchor);
    }

    private async Task AddQueueToPlaylistAsync(Boombox.Core.Models.PlaylistSummary playlist)
    {
        try
        {
            var ok = await App.CurrentApp.Services.GetRequiredService<Boombox.Core.Abstractions.IInnerTubeWriteClient>()
                .AddTracksToPlaylistAsync(playlist.PlaylistId, Queue.VideoIds);
            ViewModel.ShowBanner(
                ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                Loc.Get("Queue_SaveTitle"),
                ok ? Loc.Format("Queue_SavedFormat", playlist.Title) : Loc.Format("Queue_SaveFailedFormat", playlist.Title));
        }
        catch (Exception ex)
        {
            ViewModel.ShowBanner(InfoBarSeverity.Error, Loc.Get("Playlist_SaveFailedTitle"), ex.Message);
        }
    }

    private async Task SaveQueueAsNewPlaylistAsync()
    {
        var videoIds = Queue.VideoIds;
        if (XamlRoot is null || videoIds.Count == 0)
        {
            return;
        }

        try
        {
            var defaultTitle = Queue.SourceTitle ?? Loc.Get("Queue_DefaultPlaylistTitle");
            if (await TrackContextMenuBuilder.ShowPlaylistDialogAsync(XamlRoot, Loc.Get("Queue_SaveAsPlaylist"), Loc.Get("Common_Save"), initialTitle: defaultTitle) is { } created)
            {
                await ViewModel.CreatePlaylistAsync(created.Title, created.Description, created.Privacy, videoIds);
            }
        }
        catch (Exception ex)
        {
            ViewModel.ShowBanner(InfoBarSeverity.Error, Loc.Get("Playlist_SaveFailedTitle"), ex.Message);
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
