using Windows.ApplicationModel.DataTransfer;

namespace Boombox.Views.Helpers;

/// <summary>"링크 복사": puts a music.youtube.com link on the clipboard.</summary>
public static class LinkClipboard
{
    public static string TrackUrl(string videoId) => $"https://music.youtube.com/watch?v={Uri.EscapeDataString(videoId)}";

    public static void Copy(string url)
    {
        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        package.SetText(url);
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }
}
