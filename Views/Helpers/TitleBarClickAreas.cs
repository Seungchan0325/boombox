using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using Windows.Graphics;

namespace Boombox.Views.Helpers;

/// <summary>
/// Keeps the parts of the title bar area that receive clicks (instead of moving the window) exactly
/// where the controls are.
/// </summary>
/// <remarks>
/// The TitleBar control does this for its own content, but only when a size changes. Its areas stay
/// behind when content moves without being resized, and remain set while the control is hidden.
/// Only one instance should be started at a time.
/// </remarks>
public sealed class TitleBarClickAreas
{
    private readonly FrameworkElement _host;
    private readonly Func<IEnumerable<FrameworkElement?>> _controls;
    private InputNonClientPointerSource? _source;
    private RectInt32[] _applied = [];
    private bool _isCheckQueued;

    /// <param name="host">The view that contains the controls.</param>
    /// <param name="controls">The controls to keep clickable. Missing or hidden ones are skipped.</param>
    public TitleBarClickAreas(FrameworkElement host, Func<IEnumerable<FrameworkElement?>> controls)
    {
        _host = host;
        _controls = controls;
    }

    public void Start(WindowId windowId)
    {
        if (_source is not null)
        {
            return;
        }

        _applied = [];
        _source = InputNonClientPointerSource.GetForWindowId(windowId);
        _source.RegionsChanged += OnRegionsChanged;
        _host.LayoutUpdated += OnLayoutUpdated;
        Apply(force: true);
    }

    public void Stop()
    {
        if (_source is { } source)
        {
            _source = null;
            _host.LayoutUpdated -= OnLayoutUpdated;
            try
            {
                source.RegionsChanged -= OnRegionsChanged;
            }
            catch (ObjectDisposedException)
            {
                // The window has closed, and its handlers went with it.
            }
        }
    }

    // Raised for every layout pass in the window, so this only reads positions unless one changed.
    private void OnLayoutUpdated(object? sender, object e) => Apply(force: false);

    private void OnRegionsChanged(InputNonClientPointerSource sender, NonClientRegionsChangedEventArgs args)
    {
        // Wait until whoever is changing the areas has finished, then check the result once.
        if (!_isCheckQueued)
        {
            _isCheckQueued = _host.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                _isCheckQueued = false;
                Apply(force: true);
            });
        }
    }

    /// <param name="force">Also compares with the areas that are really set, which costs a system call.</param>
    private void Apply(bool force)
    {
        if (_source is not { } source || _host.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        var wanted = Measure(xamlRoot);
        if (!force && wanted.SequenceEqual(_applied))
        {
            return;
        }

        _applied = wanted;

        try
        {
            // GetRegionRects returns null, not an empty array, when there are none.
            var current = (RectInt32[]?)source.GetRegionRects(NonClientRegionKind.Passthrough) ?? [];
            if (!wanted.SequenceEqual(current))
            {
                if (wanted.Length > 0)
                {
                    source.SetRegionRects(NonClientRegionKind.Passthrough, wanted);
                }
                else
                {
                    source.ClearRegionRects(NonClientRegionKind.Passthrough);
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // The window has closed (RO_E_CLOSED), but its content still gets layout passes. This
            // runs inside a LayoutUpdated handler, where an exception ends the app, so stop instead.
            Stop();
        }
    }

    private RectInt32[] Measure(XamlRoot xamlRoot)
    {
        var scale = xamlRoot.RasterizationScale;
        var areas = new List<RectInt32>();
        foreach (var control in _controls())
        {
            // The size is zero while the control, or anything it's in, is collapsed.
            if (control is not { IsLoaded: true, Visibility: Visibility.Visible, ActualWidth: > 0, ActualHeight: > 0 })
            {
                continue;
            }

            var bounds = control.TransformToVisual(null).TransformBounds(new Rect(0, 0, control.ActualWidth, control.ActualHeight));
            areas.Add(new RectInt32(
                (int)Math.Round(bounds.X * scale),
                (int)Math.Round(bounds.Y * scale),
                (int)Math.Round(bounds.Width * scale),
                (int)Math.Round(bounds.Height * scale)));
        }

        return [.. areas];
    }
}
