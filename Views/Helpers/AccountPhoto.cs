using Boombox.Controls;
using Boombox.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Boombox.Views.Helpers;

/// <summary>
/// Shows the Google account photo in a PersonPicture, through the artwork disk cache so it also
/// works offline. The initials stay until it has loaded, or if it can't be.
/// </summary>
public static class AccountPhoto
{
    // Enough for the largest use (40 px) at 400% scaling.
    private const int PhotoSize = 192;

    // After these, it's tried again the next time the picture is loaded (e.g. its flyout opens).
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    public static readonly DependencyProperty UrlProperty = DependencyProperty.RegisterAttached(
        "Url",
        typeof(string),
        typeof(AccountPhoto),
        new PropertyMetadata(null, OnUrlChanged));

    /// <summary>The URL being loaded now, so that Loaded doesn't start a second load of it.</summary>
    private static readonly DependencyProperty LoadingUrlProperty = DependencyProperty.RegisterAttached(
        "LoadingUrl",
        typeof(string),
        typeof(AccountPhoto),
        new PropertyMetadata(null));

    public static string? GetUrl(PersonPicture picture) => (string?)picture.GetValue(UrlProperty);

    public static void SetUrl(PersonPicture picture, string? value) => picture.SetValue(UrlProperty, value);

    private static void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PersonPicture picture)
        {
            return;
        }

        // Never leave the previous account's photo up while the new one loads.
        picture.ProfilePicture = null;
        picture.Loaded -= OnLoaded;
        if (e.NewValue is string url && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            picture.Loaded += OnLoaded;
            _ = LoadAsync(picture, url);
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is PersonPicture { ProfilePicture: null } picture && GetUrl(picture) is { } url)
        {
            _ = LoadAsync(picture, url);
        }
    }

    /// <summary>Does nothing until the picture is in the window: Loaded calls this again.</summary>
    private static async Task LoadAsync(PersonPicture picture, string url)
    {
        if (!IsWaitingFor(picture, url) ||
            string.Equals((string?)picture.GetValue(LoadingUrlProperty), url, StringComparison.Ordinal))
        {
            return;
        }

        picture.SetValue(LoadingUrlProperty, url);
        try
        {
            for (var attempt = 0; IsWaitingFor(picture, url); attempt++)
            {
                if (await TryLoadPhotoAsync(url) is { } photo)
                {
                    if (IsWaitingFor(picture, url))
                    {
                        picture.ProfilePicture = photo;
                    }

                    return;
                }

                if (attempt == RetryDelays.Length)
                {
                    return;
                }

                await Task.Delay(RetryDelays[attempt]);
            }
        }
        finally
        {
            // A newer load of another URL may have replaced it.
            if (string.Equals((string?)picture.GetValue(LoadingUrlProperty), url, StringComparison.Ordinal))
            {
                picture.ClearValue(LoadingUrlProperty);
            }
        }
    }

    private static bool IsWaitingFor(PersonPicture picture, string url)
        => picture.IsLoaded &&
           picture.ProfilePicture is null &&
           string.Equals(GetUrl(picture), url, StringComparison.Ordinal);

    private static async Task<BitmapImage?> TryLoadPhotoAsync(string url)
    {
        try
        {
            if (await CachedArtworkImage.GetOrDownloadArtworkPathAsync(ArtworkUrl.ForSize(url, PhotoSize) ?? url) is not { } path)
            {
                DiagLog.Write("Account", "Photo download failed");
                return null;
            }

            // From a stream, because it's decoded here and errors are thrown. With a URI it's decoded
            // later, and if that fails PersonPicture just shows the initials.
            using var stream = await FileRandomAccessStream.OpenAsync(path, FileAccessMode.Read);
            var photo = new BitmapImage { DecodePixelWidth = PhotoSize };
            await photo.SetSourceAsync(stream);
            return photo;
        }
        catch (Exception ex)
        {
            DiagLog.Write("Account", $"Photo failed: {ex.Message}");
            return null;
        }
    }
}
