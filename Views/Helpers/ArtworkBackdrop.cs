using System.Runtime.InteropServices.WindowsRuntime;
using Boombox.Controls;
using Boombox.Core;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Boombox.Views.Helpers;

/// <summary>Creates the soft, dark version of an album cover behind the now-playing view.</summary>
public static class ArtworkBackdrop
{
    private const int SourceSize = 48;
    private const int OutputSize = 320;

    /// <summary>Call on the UI thread. Returns null if the cover can't be loaded.</summary>
    public static async Task<WriteableBitmap?> CreateAsync(string artworkUrl)
    {
        try
        {
            // The small cover is usually cached already, and is there offline for saved tracks.
            if (await CachedArtworkImage.GetOrDownloadArtworkPathAsync(artworkUrl) is not { } path)
            {
                return null;
            }

            var pixels = await Task.Run(async () => BackdropBlur.Render(await DecodeAsync(path), SourceSize, OutputSize));
            var bitmap = new WriteableBitmap(OutputSize, OutputSize);
            pixels.CopyTo(0, bitmap.PixelBuffer, 0, pixels.Length);
            bitmap.Invalidate();
            return bitmap;
        }
        catch (Exception ex)
        {
            DiagLog.Write("Artwork", $"Backdrop failed: {ex.Message}");
            return null;
        }
    }

    private static async Task<byte[]> DecodeAsync(string path)
    {
        using var stream = await FileRandomAccessStream.OpenAsync(path, FileAccessMode.Read);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var pixels = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform
            {
                ScaledWidth = SourceSize,
                ScaledHeight = SourceSize,
                InterpolationMode = BitmapInterpolationMode.Fant
            },
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.ColorManageToSRgb);
        return pixels.DetachPixelData();
    }
}
