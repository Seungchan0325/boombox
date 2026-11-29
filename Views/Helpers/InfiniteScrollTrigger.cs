using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Views.Helpers;

/// <summary>
/// Loads the next page automatically when a vertical ScrollViewer is scrolled to (or near) its end.
/// Also re-checks after each load and whenever the content or viewport changes size, so a page whose
/// content doesn't fill the viewport keeps loading until it does (or there is nothing more to load).
/// </summary>
public sealed class InfiniteScrollTrigger
{
    private const double MinimumThreshold = 400;

    private readonly ScrollViewer _scrollViewer;
    private readonly Func<bool> _canLoad;
    private readonly Func<Task> _loadAsync;
    private bool _isLoading;

    private InfiniteScrollTrigger(ScrollViewer scrollViewer, Func<bool> canLoad, Func<Task> loadAsync)
    {
        _scrollViewer = scrollViewer;
        _canLoad = canLoad;
        _loadAsync = loadAsync;

        _scrollViewer.ViewChanged += (_, _) => TryLoad();
        _scrollViewer.SizeChanged += (_, _) => TryLoad();
        if (_scrollViewer.Content is FrameworkElement content)
        {
            content.SizeChanged += (_, _) => TryLoad();
        }
    }

    /// <param name="canLoad">True when another page exists and no load (initial or paging) is in flight.</param>
    /// <param name="loadAsync">Loads and appends the next page.</param>
    public static InfiniteScrollTrigger Attach(ScrollViewer scrollViewer, Func<bool> canLoad, Func<Task> loadAsync) =>
        new(scrollViewer, canLoad, loadAsync);

    /// <summary>Re-evaluate now, e.g. after the source of <c>canLoad</c> changed without a scroll or resize.</summary>
    public void TryLoad()
    {
        // An unloaded ScrollViewer reports 0/0 extents, which looks like "at the end" and would
        // keep paging a page the user already left.
        if (!_scrollViewer.IsLoaded || _isLoading || !_canLoad() || !IsNearEnd())
        {
            return;
        }

        _ = LoadAsync();
    }

    private bool IsNearEnd()
    {
        // "Near the end" = within ~3/4 of a screen of the bottom (and at least 400 DIPs).
        var threshold = Math.Max(MinimumThreshold, _scrollViewer.ViewportHeight * 0.75);
        return _scrollViewer.ScrollableHeight - _scrollViewer.VerticalOffset <= threshold;
    }

    private async Task LoadAsync()
    {
        _isLoading = true;
        try
        {
            await _loadAsync();
        }
        finally
        {
            _isLoading = false;
        }

        // The new page may still not fill the viewport; check again after layout settles.
        _scrollViewer.DispatcherQueue?.TryEnqueue(TryLoad);
    }
}
