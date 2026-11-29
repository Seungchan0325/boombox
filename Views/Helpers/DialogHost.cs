using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Views.Helpers;

/// <summary>
/// Shows ContentDialogs one at a time. WinUI allows only one open ContentDialog per XamlRoot;
/// a second ShowAsync (e.g. from a fast double click) throws a COMException, which in an
/// async void handler ends the app.
/// </summary>
public static class DialogHost
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <returns>The dialog result, or <see cref="ContentDialogResult.None"/> if another dialog is open.</returns>
    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog, XamlRoot xamlRoot)
    {
        if (!await Gate.WaitAsync(0).ConfigureAwait(true))
        {
            return ContentDialogResult.None;
        }

        try
        {
            dialog.XamlRoot = xamlRoot;

            // Dialogs open in the popup root, outside the app's RequestedTheme; match the
            // theme the app content is actually using.
            if (xamlRoot.Content is FrameworkElement root)
            {
                dialog.RequestedTheme = root.ActualTheme;
            }

            return await dialog.ShowAsync();
        }
        catch (COMException)
        {
            // Another dialog (not shown through this helper) is already open.
            return ContentDialogResult.None;
        }
        finally
        {
            Gate.Release();
        }
    }
}
