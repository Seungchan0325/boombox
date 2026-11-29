using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;

namespace Boombox.Controls;

/// <summary>
/// Disk-cached artwork image control that enforces DecodePixelWidth to keep GPU texture RAM minimal.
/// </summary>
public sealed partial class CachedArtworkImage : UserControl
{
    private static readonly HttpClient ArtworkHttpClient = new(new SocketsHttpHandler
    {
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static readonly ConcurrentDictionary<string, Task<string?>> InFlightDownloads = new(StringComparer.Ordinal);
    private static readonly string CacheDirectory = EnsureCacheDirectory();

    public static readonly DependencyProperty SourceUrlProperty = DependencyProperty.Register(
        nameof(SourceUrl),
        typeof(string),
        typeof(CachedArtworkImage),
        new PropertyMetadata(null, OnSourceUrlChanged));

    public static readonly DependencyProperty DecodePixelWidthProperty = DependencyProperty.Register(
        nameof(DecodePixelWidth),
        typeof(int),
        typeof(CachedArtworkImage),
        new PropertyMetadata(120, OnDecodePixelWidthChanged));

    public static readonly DependencyProperty ImageCornerRadiusProperty = DependencyProperty.Register(
        nameof(ImageCornerRadius),
        typeof(CornerRadius),
        typeof(CachedArtworkImage),
        new PropertyMetadata(new CornerRadius(4)));

    public static readonly DependencyProperty PlaceholderGlyphProperty = DependencyProperty.Register(
        nameof(PlaceholderGlyph),
        typeof(string),
        typeof(CachedArtworkImage),
        new PropertyMetadata("\uE8D6"));

    public string? SourceUrl
    {
        get => (string?)GetValue(SourceUrlProperty);
        set => SetValue(SourceUrlProperty, value);
    }

    public int DecodePixelWidth
    {
        get => (int)GetValue(DecodePixelWidthProperty);
        set => SetValue(DecodePixelWidthProperty, value);
    }

    public CornerRadius ImageCornerRadius
    {
        get => (CornerRadius)GetValue(ImageCornerRadiusProperty);
        set => SetValue(ImageCornerRadiusProperty, value);
    }

    public string PlaceholderGlyph
    {
        get => (string)GetValue(PlaceholderGlyphProperty);
        set => SetValue(PlaceholderGlyphProperty, value);
    }

    public CachedArtworkImage()
    {
        InitializeComponent();
    }

    private static void OnSourceUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CachedArtworkImage control)
        {
            _ = control.LoadArtworkAsync(e.NewValue as string);
        }
    }

    private static void OnDecodePixelWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CachedArtworkImage control && !string.IsNullOrWhiteSpace(control.SourceUrl))
        {
            _ = control.LoadArtworkAsync(control.SourceUrl);
        }
    }

    private async Task LoadArtworkAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            ClearImage();
            return;
        }

        // Clear stale artwork immediately while loading new URL.
        ClearImage();

        var filePath = await GetOrDownloadArtworkPathAsync(url).ConfigureAwait(true);
        if (filePath is null || !string.Equals(SourceUrl, url, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var decodeWidth = Math.Max(32, DecodePixelWidth);
            var bitmap = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Logical,
                DecodePixelWidth = decodeWidth
            };
            bitmap.ImageFailed += (_, _) =>
            {
                if (string.Equals(SourceUrl, url, StringComparison.Ordinal))
                {
                    ClearImage();
                }
            };
            bitmap.ImageOpened += (_, _) =>
            {
                if (string.Equals(SourceUrl, url, StringComparison.Ordinal))
                {
                    PlaceholderIcon.Visibility = Visibility.Collapsed;
                }
            };
            bitmap.UriSource = new Uri(filePath);
            ArtworkImage.Source = bitmap;
        }
        catch
        {
            ClearImage();
        }
    }

    private void ClearImage()
    {
        ArtworkImage.Source = null;
        PlaceholderIcon.Visibility = Visibility.Visible;
    }

    internal static Task<string?> GetOrDownloadArtworkPathAsync(string url)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        var cachePath = Path.Combine(CacheDirectory, $"{hash}.img");
        if (File.Exists(cachePath))
        {
            return Task.FromResult<string?>(cachePath);
        }

        return InFlightDownloads.GetOrAdd(cachePath, _ => DownloadToCacheAsync(url, cachePath));
    }

    private static async Task<string?> DownloadToCacheAsync(string url, string cachePath)
    {
        try
        {
            var bytes = await ArtworkHttpClient.GetByteArrayAsync(url).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return null;
            }

            var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(tempPath, bytes).ConfigureAwait(false);
            File.Move(tempPath, cachePath, overwrite: true);
            return cachePath;
        }
        catch
        {
            return null;
        }
        finally
        {
            InFlightDownloads.TryRemove(cachePath, out _);
        }
    }

    private static string EnsureCacheDirectory()
    {
        string baseDir;
        try
        {
            baseDir = ApplicationData.Current.LocalCacheFolder.Path;
        }
        catch
        {
            baseDir = Path.GetTempPath();
        }

        var dir = Path.Combine(baseDir, "artwork");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
