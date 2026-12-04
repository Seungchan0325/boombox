using Boombox.Core;
using Boombox.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Views.Helpers;

internal static class MenuActions
{
    /// <summary>
    /// Runs a menu item's async action. Click handlers are async void, and an exception escaping
    /// one ends the app, so a failure is reported in a banner titled with the item's text instead.
    /// </summary>
    public static async Task RunGuardedAsync(Func<Task> action, ShellViewModel shell, string title)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            DiagLog.Write("Menu", $"'{title}' failed: {ex.Message}");
            shell.ShowBanner(InfoBarSeverity.Error, title, ex.Message);
        }
    }
}
