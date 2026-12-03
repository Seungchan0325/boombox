using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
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

    // Disk cache bounds. Trimmed oldest-access-first once per session and then
    // every TrimEveryNDownloads new files.
    private const long MaxCacheBytes = 256L * 1024 * 1024;
    private const int MaxCacheFiles = 4000;
    private const int TrimEveryNDownloads = 200;
    private static int _downloadsSinceTrim = TrimEveryNDownloads;
    private static int _trimRunning;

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

    public static readonly DependencyProperty HasOutlineProperty = DependencyProperty.Register(
        nameof(HasOutline),
        typeof(bool),
        typeof(CachedArtworkImage),
        new PropertyMetadata(true, OnHasOutlineChanged));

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

    /// <summary>Draws a thin edge around the image. False where it's over other artwork, e.g. in the now playing view.</summary>
    public bool HasOutline
    {
        get => (bool)GetValue(HasOutlineProperty);
        set => SetValue(HasOutlineProperty, value);
    }

    /// <summary>The image on screen now, or null while there is none.</summary>
    public ImageSource? CurrentImage => ArtworkImage.Source;

    // (url, decode width) currently shown or being loaded; used to drop duplicate requests.
    private string? _activeUrl;
    private int _activeDecodeWidth;
    private bool _loadQueued;

    public CachedArtworkImage()
    {
        InitializeComponent();
        Loaded += (_, _) => RequestLoad();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => RequestLoad());

        // Subscribed once on the Image, not on each BitmapImage: a handler per BitmapImage kept
        // replaced bitmaps alive through several GCs (962 ImageFailed handlers alive after 12
        // home refreshes, 312 with this).
        ArtworkImage.ImageOpened += ArtworkImage_ImageOpened;
        ArtworkImage.ImageFailed += ArtworkImage_ImageFailed;
    }

    // The Image raises these for the source it shows now, so a bitmap that was replaced
    // before it opened can't hide the placeholder of the next one.
    private void ArtworkImage_ImageOpened(object sender, RoutedEventArgs e)
    {
        if (ArtworkImage.Source is not null)
        {
            PlaceholderIcon.Visibility = Visibility.Collapsed;
            UpdateOutline();
        }
    }

    private void ArtworkImage_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _activeUrl = null;
        ClearImage();
    }

    private static void OnSourceUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CachedArtworkImage control)
        {
            control.RequestLoad();
        }
    }

    private static void OnDecodePixelWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CachedArtworkImage control)
        {
            control.RequestLoad();
        }
    }

    private static void OnHasOutlineChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((CachedArtworkImage)d).UpdateOutline();

    /// <summary>
    /// Coalesces SourceUrl / DecodePixelWidth / Loaded / Visibility changes into a single
    /// load on the next dispatcher tick, and only decodes once the image is actually in the
    /// live tree and visible.
    /// </summary>
    private void RequestLoad()
    {
        if (_loadQueued)
        {
            return;
        }

        _loadQueued = true;
        if (DispatcherQueue is null || !DispatcherQueue.TryEnqueue(RunQueuedLoad))
        {
            RunQueuedLoad();
        }
    }

    private void RunQueuedLoad()
    {
        _loadQueued = false;

        var url = SourceUrl;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            _activeUrl = null;
            ClearImage();
            return;
        }

        if (!IsLoaded || Visibility == Visibility.Collapsed)
        {
            // Deferred: Loaded / Visibility callbacks re-request once the image can be seen.
            // A recycled element must not keep showing the previous item's artwork meanwhile.
            if (!string.Equals(_activeUrl, url, StringComparison.Ordinal))
            {
                _activeUrl = null;
                ClearImage();
            }

            return;
        }

        var decodeWidth = Math.Max(32, DecodePixelWidth);
        if (string.Equals(_activeUrl, url, StringComparison.Ordinal) && _activeDecodeWidth == decodeWidth)
        {
            return;
        }

        _activeUrl = url;
        _activeDecodeWidth = decodeWidth;
        _ = LoadArtworkAsync(url, decodeWidth);
    }

    private bool IsCurrent(string url, int decodeWidth)
        => string.Equals(_activeUrl, url, StringComparison.Ordinal) && _activeDecodeWidth == decodeWidth;

    private async Task LoadArtworkAsync(string url, int decodeWidth)
    {
        // Clear stale artwork immediately while loading new URL.
        ClearImage();

        var filePath = await GetOrDownloadArtworkPathAsync(url).ConfigureAwait(true);
        if (!IsCurrent(url, decodeWidth))
        {
            return;
        }

        if (filePath is null)
        {
            // Allow a retry the next time this image is (re)loaded instead of treating the
            // failed (url, width) as already shown.
            _activeUrl = null;
            return;
        }

        try
        {
            var bitmap = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Logical,
                DecodePixelWidth = decodeWidth
            };
            bitmap.UriSource = new Uri(filePath);
            ArtworkImage.Source = bitmap;
        }
        catch
        {
            _activeUrl = null;
            ClearImage();
        }
    }

    private void ClearImage()
    {
        ArtworkImage.Source = null;
        PlaceholderIcon.Visibility = Visibility.Visible;
        UpdateOutline();
    }

    // The placeholder is hidden only while an image is showing.
    private void UpdateOutline()
        => OutlineBorder.Visibility = HasOutline && PlaceholderIcon.Visibility == Visibility.Collapsed
            ? Visibility.Visible
            : Visibility.Collapsed;

    internal static async Task<string?> GetOrDownloadArtworkPathAsync(string url)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        var cachePath = Path.Combine(CacheDirectory, $"{hash}.img");

        // All disk access (existence check, LRU touch, download) runs off the UI thread;
        // this is called for every card realized while scrolling.
        var task = InFlightDownloads.GetOrAdd(cachePath, _ => Task.Run(() => ResolveCachedOrDownloadAsync(url, cachePath)));
        try
        {
            return await task.ConfigureAwait(true);
        }
        finally
        {
            // Remove only this task; the entry may already belong to a newer request.
            InFlightDownloads.TryRemove(new KeyValuePair<string, Task<string?>>(cachePath, task));
        }
    }

    private static async Task<string?> ResolveCachedOrDownloadAsync(string url, string cachePath)
    {
        try
        {
            var info = new FileInfo(cachePath);
            if (info.Exists)
            {
                // Refresh the LRU timestamp at most once an hour per file.
                if (DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromHours(1))
                {
                    TouchCacheFile(cachePath);
                }

                return cachePath;
            }

            if (Boombox.Storage.OfflineRepository.FindArtwork(url) is { } offlinePath)
            {
                return offlinePath;
            }

            var bytes = await ArtworkHttpClient.GetByteArrayAsync(url).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return null;
            }

            var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(tempPath, bytes).ConfigureAwait(false);
            File.Move(tempPath, cachePath, overwrite: true);
            ScheduleCacheTrim();
            return cachePath;
        }
        catch
        {
            return null;
        }
    }

    private static void TouchCacheFile(string path)
    {
        // Last-write time doubles as the LRU timestamp (last-access time is often disabled on NTFS).
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch
        {
            // Best effort; a stale timestamp only makes the file an earlier eviction candidate.
        }
    }

    private static void ScheduleCacheTrim()
    {
        if (Interlocked.Increment(ref _downloadsSinceTrim) < TrimEveryNDownloads)
        {
            return;
        }

        if (Interlocked.Exchange(ref _trimRunning, 1) == 1)
        {
            return;
        }

        Interlocked.Exchange(ref _downloadsSinceTrim, 0);
        _ = Task.Run(() =>
        {
            try
            {
                TrimCache();
            }
            finally
            {
                Interlocked.Exchange(ref _trimRunning, 0);
            }
        });
    }

    internal static void TrimCache()
    {
        try
        {
            var files = new DirectoryInfo(CacheDirectory)
                .EnumerateFiles("*.img")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            long total = 0;
            for (var i = 0; i < files.Count; i++)
            {
                total += files[i].Length;
                if (i < MaxCacheFiles && total <= MaxCacheBytes)
                {
                    continue;
                }

                try
                {
                    files[i].Delete();
                }
                catch
                {
                    // File may be open by a decoder; it will be retried on the next trim.
                }
            }

            // Temp files from downloads interrupted by a crash or kill.
            var staleBefore = DateTime.UtcNow - TimeSpan.FromHours(1);
            foreach (var tmp in new DirectoryInfo(CacheDirectory).EnumerateFiles("*.tmp"))
            {
                try
                {
                    if (tmp.LastWriteTimeUtc < staleBefore)
                    {
                        tmp.Delete();
                    }
                }
                catch
                {
                    // Best effort.
                }
            }
        }
        catch
        {
            // Cache trimming must never affect artwork loading.
        }
    }

    private static string EnsureCacheDirectory()
    {
        var baseDir = Boombox.Storage.AppDataPaths.GetLocalCacheFolderPath();

        var dir = Path.Combine(baseDir, "artwork");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
