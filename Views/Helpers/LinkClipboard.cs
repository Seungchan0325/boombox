using Boombox.Core;
using Boombox.ViewModels;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Boombox.Views.Helpers;

/// <summary>"링크 복사": puts a music.youtube.com link on the clipboard.</summary>
public static class LinkClipboard
{
    public static string TrackUrl(string videoId) => $"https://music.youtube.com/watch?v={Uri.EscapeDataString(videoId)}";

    /// <summary>
    /// False when the clipboard couldn't be written: another app holding it open makes SetContent/Flush
    /// throw (CLIPBRD_E_CANT_OPEN), and from a menu click that exception would end the app.
    /// </summary>
    public static bool Copy(string url)
    {
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(url);
            Clipboard.SetContent(package);
            Clipboard.Flush();
            return true;
        }
        catch (Exception ex)
        {
            DiagLog.Write("Clipboard", $"Copying a link failed: {ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Copies <paramref name="url"/> and says whether it worked.</summary>
    public static void CopyWithFeedback(ShellViewModel shell, string url, string title)
    {
        if (Copy(url))
        {
            shell.ShowBanner(InfoBarSeverity.Success, Loc.Get("Common_LinkCopied"), Loc.Format("Common_LinkCopiedFormat", title));
        }
        else
        {
            shell.ShowBanner(InfoBarSeverity.Warning, Loc.Get("Common_LinkCopyFailed"), Loc.Get("Common_LinkCopyFailedMessage"));
        }
    }
}
