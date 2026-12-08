using Microsoft.UI.Xaml.Controls;

namespace Boombox.Views.Helpers;

/// <summary>
/// Works around a use-after-free in the WinUI <see cref="TitleBar"/> (Windows App SDK 2.7.0,
/// controls/dev/TitleBar/TitleBar.cpp).
/// </summary>
/// <remarks>
/// While <c>IconSource</c> is set and the control has a XamlRoot, <c>TitleBar::UpdateIcon</c>
/// subscribes to the window's <c>InputNonClientPointerSource.WindowRectChanged</c> with a delegate
/// that holds a raw <c>this</c>. Only <c>UpdateIcon</c>'s "no icon" branch revokes it, and only
/// while the control still caches that source (it drops the cache once its XamlRoot is gone); the
/// destructor never does. A TitleBar released with its icon set therefore leaves a dangling
/// handler on the window. The next move/size session of the window (a touch or a drag on the
/// title bar: WM_SYSCOMMAND, then WM_WINDOWPOSCHANGING) raises WindowRectChanged and calls
/// <c>UpdateIconRegion</c> on freed memory: an access violation in
/// Microsoft.UI.Xaml.Controls.dll (TitleBar::GetAppWindowId reading XamlRoot).
/// So clear the icon while the TitleBar is still in the window, before letting it go.
/// </remarks>
internal static class TitleBarIcon
{
    public static void Release(TitleBar titleBar) => titleBar.IconSource = null;
}
