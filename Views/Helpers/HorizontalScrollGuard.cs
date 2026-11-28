using System.Runtime.CompilerServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace Boombox.Views.Helpers;

/// <summary>
/// Prevents WinUI 3 horizontal ScrollViewers from hijacking vertical mouse-wheel events.
/// Vertical wheel ticks are forwarded smoothly to the nearest ancestor vertical ScrollViewer,
/// while horizontal wheel / trackpad horizontal swipes (and Shift+Wheel) still scroll horizontally.
/// </summary>
public static class HorizontalScrollGuard
{
    private sealed class ScrollAccumulationState
    {
        public double TargetOffset;
        public long LastTickMs;
    }

    private static readonly ConditionalWeakTable<ScrollViewer, ScrollAccumulationState> PendingVerticalTargets = new();

    public static void Attach(ScrollViewer horizontalScrollViewer, UIElement innerContentRoot)
    {
        innerContentRoot.PointerWheelChanged += (sender, e) =>
            HandlePointerWheel(horizontalScrollViewer, e);
    }

    private static void HandlePointerWheel(ScrollViewer horizontalScrollViewer, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(horizontalScrollViewer).Properties;
        var delta = props.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        // True horizontal wheel / trackpad horizontal swipe -> let the carousel handle it natively.
        if (props.IsHorizontalMouseWheel)
        {
            return;
        }

        // Optional Shift + vertical wheel -> scroll the carousel horizontally.
        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (shiftDown)
        {
            var nextH = Math.Clamp(
                horizontalScrollViewer.HorizontalOffset - delta,
                0.0,
                horizontalScrollViewer.ScrollableWidth);
            horizontalScrollViewer.ChangeView(nextH, null, null, disableAnimation: false);
            e.Handled = true;
            return;
        }

        // Regular vertical wheel -> NEVER scroll the horizontal carousel; forward to parent page ScrollViewer!
        e.Handled = true;

        var parentVertical = FindAncestorVerticalScrollViewer(horizontalScrollViewer);
        if (parentVertical is null || parentVertical.ScrollableHeight <= 0)
        {
            return;
        }

        var nowMs = Environment.TickCount64;
        var state = PendingVerticalTargets.GetOrCreateValue(parentVertical);
        var baseOffset = nowMs - state.LastTickMs <= 220
            ? state.TargetOffset
            : parentVertical.VerticalOffset;

        // Match standard WinUI 3 wheel step (~100px per 120-unit notch)
        var step = -delta * 0.85;
        var target = Math.Clamp(baseOffset + step, 0.0, parentVertical.ScrollableHeight);
        state.TargetOffset = target;
        state.LastTickMs = nowMs;

        parentVertical.ChangeView(null, target, null, disableAnimation: false);
    }

    private static ScrollViewer? FindAncestorVerticalScrollViewer(DependencyObject start)
    {
        var current = VisualTreeHelper.GetParent(start);
        while (current is not null)
        {
            if (current is ScrollViewer sv && sv.VerticalScrollMode != ScrollMode.Disabled)
            {
                return sv;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }
}
