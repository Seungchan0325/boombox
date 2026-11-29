using System.Runtime.InteropServices;
using Boombox.Core;
using Microsoft.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Boombox.Integration;

public enum ThumbBarButton : uint
{
    Previous = 1001,
    PlayPause = 1002,
    Next = 1003
}

/// <summary>Playback state mirrored onto the thumbnail toolbar.</summary>
public readonly record struct ThumbBarState(bool HasTrack, bool IsPlaying, bool CanGoPrevious, bool CanGoNext);

/// <summary>
/// Taskbar hover-thumbnail toolbar (previous · play/pause · next) via <c>ITaskbarList3</c>
/// (02-native-playback.md §6.2). COM is called through the raw vtable so it stays NativeAOT- and
/// trim-safe without built-in COM marshalling.
/// </summary>
public sealed unsafe partial class TaskbarThumbnailService : IDisposable
{
    private const uint WmCommand = 0x0111;
    private const uint ThbnClicked = 0x1800;

    private const uint ThbIcon = 0x2;
    private const uint ThbTooltip = 0x4;
    private const uint ThbFlags = 0x8;
    private const uint ThbfEnabled = 0x0;
    private const uint ThbfDisabled = 0x1;

    private const uint ClsctxInprocServer = 0x1;

    // ITaskbarList3 vtable slots: IUnknown(0-2) · ITaskbarList(3-7) · ITaskbarList2(8) · ITaskbarList3(9-20).
    private const int SlotRelease = 2;
    private const int SlotHrInit = 3;
    private const int SlotThumbBarAddButtons = 15;
    private const int SlotThumbBarUpdateButtons = 16;

    private static readonly Guid ClsidTaskbarList = new("56FDF344-FD6D-11d0-958A-006097C9A090");
    private static readonly Guid IidTaskbarList3 = new("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF");

    private readonly WindowSubclassHost _host;
    private nint _taskbarList;
    private bool _isTaskbarButtonReady;
    private ThumbBarState _state;
    private bool _useDarkGlyphs;

    private HICON _prevIcon;
    private HICON _playIcon;
    private HICON _pauseIcon;
    private HICON _nextIcon;

    public TaskbarThumbnailService(WindowSubclassHost host)
    {
        _host = host;
        _host.AddHook(OnWindowMessage);
        _host.TaskbarButtonCreated += OnTaskbarButtonCreated;
        LoadIcons();
    }

    public event EventHandler<ThumbBarButton>? ButtonClicked;

    /// <summary>
    /// False while the window is hidden in the tray: its taskbar button is gone, so updates are skipped
    /// (no COM calls, no UI-thread work). <c>TaskbarButtonCreated</c> re-arms it on show.
    /// </summary>
    public void SuspendUpdates() => _isTaskbarButtonReady = false;

    public void Update(ThumbBarState state)
    {
        _state = state;
        if (_isTaskbarButtonReady)
        {
            PushButtons(add: false);
        }
    }

    /// <summary>The taskbar switched between light and dark: swap glyph colors.</summary>
    public void RefreshTheme()
    {
        var dark = IsSystemLightTheme();
        if (dark == _useDarkGlyphs)
        {
            return;
        }

        DestroyIcons();
        LoadIcons();
        if (_isTaskbarButtonReady)
        {
            PushButtons(add: false);
        }
    }

    private void OnTaskbarButtonCreated(object? sender, EventArgs e)
    {
        if (!EnsureTaskbarList())
        {
            return;
        }

        // Sent on first show, after AppWindow.Show() following a tray hide, and after Explorer restarts.
        // Each time the taskbar button is new, so the buttons are added again; if the shell kept them
        // (ThumbBarAddButtons fails once buttons exist) an update is enough.
        _isTaskbarButtonReady = true;
        if (!PushButtons(add: true))
        {
            PushButtons(add: false);
        }
    }

    private bool OnWindowMessage(uint message, nuint wParam, nint lParam, out nint result)
    {
        result = 0;
        if (message != WmCommand || ((uint)(wParam >> 16) & 0xFFFF) != ThbnClicked)
        {
            return false;
        }

        var id = (uint)(wParam & 0xFFFF);
        if (id is (uint)ThumbBarButton.Previous or (uint)ThumbBarButton.PlayPause or (uint)ThumbBarButton.Next)
        {
            ButtonClicked?.Invoke(this, (ThumbBarButton)id);
            return true;
        }

        return false;
    }

    private bool EnsureTaskbarList()
    {
        if (_taskbarList != 0)
        {
            return true;
        }

        var clsid = ClsidTaskbarList;
        var iid = IidTaskbarList3;
        var hr = CoCreateInstance(&clsid, 0, ClsctxInprocServer, &iid, out var instance);
        if (hr < 0 || instance == 0)
        {
            Core.DiagLog.Write("Shell", $"CoCreateInstance(TaskbarList) failed hr=0x{hr:X8}");
            return false;
        }

        var vtbl = *(nint**)instance;
        hr = ((delegate* unmanaged[Stdcall]<nint, int>)vtbl[SlotHrInit])(instance);
        if (hr < 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[SlotRelease])(instance);
            Core.DiagLog.Write("Shell", $"ITaskbarList3.HrInit failed hr=0x{hr:X8}");
            return false;
        }

        _taskbarList = instance;
        return true;
    }

    private bool PushButtons(bool add)
    {
        if (_taskbarList == 0)
        {
            return false;
        }

        var buttons = stackalloc ThumbButton[3];
        Fill(ref buttons[0], ThumbBarButton.Previous, _prevIcon, Loc.Get("Shell_Previous"), _state.HasTrack && _state.CanGoPrevious);
        Fill(ref buttons[1], ThumbBarButton.PlayPause, _state.IsPlaying ? _pauseIcon : _playIcon,
            Loc.Get(_state.IsPlaying ? "Shell_Pause" : "Shell_Play"), _state.HasTrack);
        Fill(ref buttons[2], ThumbBarButton.Next, _nextIcon, Loc.Get("Shell_Next"), _state.HasTrack && _state.CanGoNext);

        var vtbl = *(nint**)_taskbarList;
        var slot = add ? SlotThumbBarAddButtons : SlotThumbBarUpdateButtons;
        var hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, ThumbButton*, int>)vtbl[slot])(
            _taskbarList, (nint)_host.Hwnd.Value, 3, buttons);
        if (hr < 0 && !add)
        {
            Core.DiagLog.Write("Shell", $"ThumbBarUpdateButtons failed hr=0x{hr:X8}");
        }

        return hr >= 0;
    }

    private static void Fill(ref ThumbButton button, ThumbBarButton id, HICON icon, string tip, bool enabled)
    {
        button.dwMask = ThbIcon | ThbTooltip | ThbFlags;
        button.iId = (uint)id;
        button.hIcon = (nint)icon.Value;
        button.dwFlags = enabled ? ThbfEnabled : ThbfDisabled;

        var length = Math.Min(tip.Length, 259);
        fixed (char* dest = button.szTip)
        {
            tip.AsSpan(0, length).CopyTo(new Span<char>(dest, 260));
            dest[length] = '\0';
        }
    }

    private void LoadIcons()
    {
        _useDarkGlyphs = IsSystemLightTheme();
        var variant = _useDarkGlyphs ? "dark" : "light";
        var size = NativeIcon.SmallIconSize;
        _prevIcon = NativeIcon.LoadFromFile(NativeIcon.GetAssetPath("Thumbbar", $"prev-{variant}.ico"), size);
        _playIcon = NativeIcon.LoadFromFile(NativeIcon.GetAssetPath("Thumbbar", $"play-{variant}.ico"), size);
        _pauseIcon = NativeIcon.LoadFromFile(NativeIcon.GetAssetPath("Thumbbar", $"pause-{variant}.ico"), size);
        _nextIcon = NativeIcon.LoadFromFile(NativeIcon.GetAssetPath("Thumbbar", $"next-{variant}.ico"), size);
    }

    private void DestroyIcons()
    {
        NativeIcon.Destroy(ref _prevIcon);
        NativeIcon.Destroy(ref _playIcon);
        NativeIcon.Destroy(ref _pauseIcon);
        NativeIcon.Destroy(ref _nextIcon);
    }

    /// <summary>The taskbar (and its thumbnail flyouts) follow the *system* theme, not the app theme.</summary>
    private static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _host.RemoveHook(OnWindowMessage);
        _host.TaskbarButtonCreated -= OnTaskbarButtonCreated;
        _isTaskbarButtonReady = false;

        if (_taskbarList != 0)
        {
            var vtbl = *(nint**)_taskbarList;
            ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[SlotRelease])(_taskbarList);
            _taskbarList = 0;
        }

        DestroyIcons();
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* rclsid, nint pUnkOuter, uint dwClsContext, Guid* riid, out nint ppv);

    /// <summary>THUMBBUTTON (ShObjIdl_core.h), default packing.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ThumbButton
    {
        public uint dwMask;
        public uint iId;
        public uint iBitmap;
        public nint hIcon;
        public fixed char szTip[260];
        public uint dwFlags;
    }
}
