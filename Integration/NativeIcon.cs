using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Boombox.Integration;

/// <summary>Loads .ico files from the package's install folder into HICONs owned by the caller.</summary>
internal static class NativeIcon
{
    public static int SmallIconSize
    {
        get
        {
            var size = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXSMICON);
            return size > 0 ? size : 16;
        }
    }

    public static string GetAssetPath(params string[] relative)
        => Path.Combine([AppContext.BaseDirectory, "Assets", .. relative]);

    public static unsafe HICON LoadFromFile(string path, int size)
    {
        if (!File.Exists(path))
        {
            Core.DiagLog.Write("Shell", $"Icon not found: {path}");
            return HICON.Null;
        }

        fixed (char* pathPtr = path)
        {
            var handle = PInvoke.LoadImage(
                HINSTANCE.Null,
                pathPtr,
                GDI_IMAGE_TYPE.IMAGE_ICON,
                size,
                size,
                IMAGE_FLAGS.LR_LOADFROMFILE);
            return new HICON(handle.Value);
        }
    }

    public static void Destroy(ref HICON icon)
    {
        if (!icon.IsNull)
        {
            PInvoke.DestroyIcon(icon);
            icon = HICON.Null;
        }
    }
}
