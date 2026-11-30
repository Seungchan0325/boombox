using Boombox.Controls;
using Boombox.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Boombox.Views.Helpers;

/// <summary>
/// Shows the Google account photo in a PersonPicture, through the artwork disk cache so it also
/// works offline. The initials stay until it has loaded, or if it can't be.
/// </summary>
public static class AccountPhoto
{
    // Enough for the largest use (40 px) at 400% scaling.
    private const int PhotoSize = 192;

    public static readonly DependencyProperty UrlProperty = DependencyProperty.RegisterAttached(
        "Url",
        typeof(string),
        typeof(AccountPhoto),
        new PropertyMetadata(null, OnUrlChanged));

    public static string? GetUrl(PersonPicture picture) => (string?)picture.GetValue(UrlProperty);

    public static void SetUrl(PersonPicture picture, string? value) => picture.SetValue(UrlProperty, value);

    private static async void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PersonPicture picture)
        {
            return;
        }

        // Never leave the previous account's photo up while the new one loads.
        picture.ProfilePicture = null;
        if (e.NewValue is not string url || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var path = await CachedArtworkImage.GetOrDownloadArtworkPathAsync(ArtworkUrl.ForSize(url, PhotoSize) ?? url);
            if (path is not null && string.Equals(GetUrl(picture), url, StringComparison.Ordinal))
            {
                picture.ProfilePicture = new BitmapImage(new Uri(path));
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("Account", $"Photo failed: {ex.Message}");
        }
    }
}
