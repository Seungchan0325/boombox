using Boombox.Core;
using Boombox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Boombox.Controls;

/// <summary>
/// One song in the queue. The ListView plays and reorders; the row shows its state and the remove
/// button, which replaces the length on hover or while the row has focus.
/// </summary>
public sealed partial class QueueRowControl : UserControl
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item),
        typeof(QueueItemViewModel),
        typeof(QueueRowControl),
        new PropertyMetadata(null, OnItemChanged));

    public static readonly DependencyProperty IsCurrentProperty = DependencyProperty.Register(
        nameof(IsCurrent),
        typeof(bool),
        typeof(QueueRowControl),
        new PropertyMetadata(false, OnPlaybackStateChanged));

    public static readonly DependencyProperty IsPlayedProperty = DependencyProperty.Register(
        nameof(IsPlayed),
        typeof(bool),
        typeof(QueueRowControl),
        new PropertyMetadata(false, OnPlaybackStateChanged));

    private Control? _container;
    private bool _isPointerOver;

    public QueueRowControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public QueueItemViewModel? Item
    {
        get => (QueueItemViewModel?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public bool IsCurrent
    {
        get => (bool)GetValue(IsCurrentProperty);
        set => SetValue(IsCurrentProperty, value);
    }

    /// <summary>The song comes before the current one.</summary>
    public bool IsPlayed
    {
        get => (bool)GetValue(IsPlayedProperty);
        set => SetValue(IsPlayedProperty, value);
    }

    public event EventHandler<QueueItemViewModel>? RemoveClicked;

    private static void OnItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // Rows are recycled: don't carry the hover state over to another song.
        var row = (QueueRowControl)d;
        row._isPointerOver = false;
        row.UpdateChrome();
    }

    private static void OnPlaybackStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((QueueRowControl)d).UpdatePlaybackState();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Keyboard focus lands on the ListViewItem, outside this control.
        DetachContainer();
        _container = FindContainer();
        if (_container is not null)
        {
            _container.GotFocus += Container_GotFocus;
            _container.LostFocus += Container_LostFocus;
        }

        UpdatePlaybackState();
        UpdateChrome();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // Unloaded can arrive after a later Loaded when the row is moved or recycled.
        if (!IsLoaded)
        {
            DetachContainer();
            _isPointerOver = false;
        }
    }

    private void DetachContainer()
    {
        if (_container is not null)
        {
            _container.GotFocus -= Container_GotFocus;
            _container.LostFocus -= Container_LostFocus;
            _container = null;
        }
    }

    /// <summary>
    /// The ListViewItem holding this row, found by asking for its list rather than by type: under
    /// NativeAOT it comes back typed as a plain ContentControl, so keyboard focus never showed the
    /// remove button in Release builds.
    /// </summary>
    private Control? FindContainer()
    {
        DependencyObject? element = this;
        while (element is not null && ItemsControl.ItemsControlFromItemContainer(element) is null)
        {
            element = VisualTreeHelper.GetParent(element);
        }

        return element as Control;
    }

    private void Container_GotFocus(object sender, RoutedEventArgs e) => UpdateChrome();

    // Focus may be moving between the row and its remove button: wait until it has settled.
    private void Container_LostFocus(object sender, RoutedEventArgs e)
        => DispatcherQueue.TryEnqueue(() => UpdateChrome());

    private void RowRoot_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOver = true;
        UpdateChrome();
    }

    private void RowRoot_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOver = false;
        UpdateChrome();
    }

    private void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (Item is { } item)
        {
            RemoveClicked?.Invoke(this, item);
        }
    }

    private void UpdatePlaybackState()
    {
        VisualStateManager.GoToState(this, IsCurrent ? "Current" : IsPlayed ? "Played" : "Upcoming", useTransitions: false);
        if (_container is not null)
        {
            AutomationProperties.SetItemStatus(_container, IsCurrent ? Loc.Get("Queue_NowPlaying") : string.Empty);
        }
    }

    private void UpdateChrome()
        => VisualStateManager.GoToState(
            this,
            _isPointerOver || IsKeyboardFocusWithin() ? "ChromeVisible" : "ChromeHidden",
            useTransitions: false);

    /// <summary>Keyboard only: a clicked row keeps focus, but shouldn't keep its hover look.</summary>
    private bool IsKeyboardFocusWithin()
    {
        if (_container is null || XamlRoot is null ||
            FocusManager.GetFocusedElement(XamlRoot) is not Control { FocusState: FocusState.Keyboard } focused)
        {
            return false;
        }

        DependencyObject? element = focused;
        while (element is not null && !ReferenceEquals(element, _container))
        {
            element = VisualTreeHelper.GetParent(element);
        }

        return element is not null;
    }
}
