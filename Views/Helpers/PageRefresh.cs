using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Boombox.Views.Helpers;

/// <summary>
/// Wires a page's <see cref="RefreshContainer"/> (pull-to-refresh) to a refresh action.
/// RefreshContainer only responds to touch / pen pulls, so F5 is also bound to
/// <see cref="RefreshContainer.RequestRefresh"/> for mouse and keyboard users; both paths
/// show the same refresh indicator and run the same action.
/// </summary>
public static class PageRefresh
{
    public static void Attach(RefreshContainer container, Func<Task> refreshAsync)
    {
        var isRefreshing = false;

        container.RefreshRequested += async (_, args) =>
        {
            using var deferral = args.GetDeferral();
            if (isRefreshing)
            {
                return;
            }

            isRefreshing = true;
            try
            {
                await refreshAsync();
            }
            finally
            {
                isRefreshing = false;
            }
        };

        var f5 = new KeyboardAccelerator { Key = VirtualKey.F5 };
        f5.Invoked += (_, args) =>
        {
            args.Handled = true;
            container.RequestRefresh();
        };
        container.KeyboardAccelerators.Add(f5);
    }
}
