using Boombox.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Boombox.Integration;

public enum TrayCommand
{
    PlayPause = 10,
    Previous = 11,
    Next = 12,
    ToggleMiniPlayer = 20,
    OpenWindow = 21,
    Quit = 30
}

/// <summary>What the tray context menu shows; read at the moment the menu opens.</summary>
public sealed record TrayMenuState(string Header, bool HasTrack, bool IsPlaying, bool CanGoPrevious, bool CanGoNext, bool IsMiniPlayer, bool CanToggleMiniPlayer);

/// <summary>
/// <c>Shell_NotifyIconW</c> tray icon (NOTIFYICON_VERSION_4) with a Win32 context menu
/// (04-app-architecture.md §5.1). Re-adds itself when Explorer restarts.
/// </summary>
public sealed partial class TrayIconService : IDisposable
{
    private const uint IconId = 1;
    private const uint NotifyIconVersion4 = 4;

    private const uint WmContextMenu = 0x007B;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmNull = 0x0000;
    private const uint NinSelect = 0x0400;
    private const uint NinKeySelect = 0x0401;
    private const uint HeaderCommandId = 1;

    private readonly WindowSubclassHost _host;
    private readonly Func<TrayMenuState> _menuStateProvider;
    private HICON _icon;
    private string _tooltip = "Boombox Deck";
    private bool _added;
    private bool _disposed;

    public TrayIconService(WindowSubclassHost host, Func<TrayMenuState> menuStateProvider)
    {
        _host = host;
        _menuStateProvider = menuStateProvider;
        _icon = NativeIcon.LoadFromFile(NativeIcon.GetAssetPath("AppIcon.ico"), NativeIcon.SmallIconSize);

        _host.AddHook(OnWindowMessage);
        _host.TaskbarCreated += OnTaskbarCreated;
    }

    /// <summary>Left click / Enter on the icon.</summary>
    public event EventHandler? Activated;

    public event EventHandler<TrayCommand>? CommandInvoked;

    public bool IsVisible => _added;

    public void Show()
    {
        if (_disposed || _added)
        {
            return;
        }

        var data = CreateData();
        data.uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_MESSAGE | NOTIFY_ICON_DATA_FLAGS.NIF_ICON |
                      NOTIFY_ICON_DATA_FLAGS.NIF_TIP | NOTIFY_ICON_DATA_FLAGS.NIF_SHOWTIP;
        data.uCallbackMessage = WindowSubclassHost.WmAppTrayIcon;
        data.hIcon = _icon;
        data.szTip = _tooltip;

        _added = PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_ADD, in data);
        if (_added)
        {
            data.Anonymous.uVersion = NotifyIconVersion4;
            PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_SETVERSION, in data);
        }

        Core.DiagLog.Write("Shell", $"Tray icon added={_added}");
    }

    public void Hide()
    {
        if (!_added)
        {
            return;
        }

        var data = CreateData();
        PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_DELETE, in data);
        _added = false;
    }

    public void SetTooltip(string tooltip)
    {
        var text = ShellTextFormat.Truncate(tooltip, ShellTextFormat.TrayTooltipMaxChars);
        if (string.Equals(text, _tooltip, StringComparison.Ordinal))
        {
            return;
        }

        _tooltip = text;
        if (!_added)
        {
            return;
        }

        var data = CreateData();
        data.uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_TIP | NOTIFY_ICON_DATA_FLAGS.NIF_SHOWTIP;
        data.szTip = _tooltip;
        PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, in data);
    }

    private unsafe NOTIFYICONDATAW CreateData() => new()
    {
        cbSize = (uint)sizeof(NOTIFYICONDATAW),
        hWnd = _host.Hwnd,
        uID = IconId
    };

    private void OnTaskbarCreated(object? sender, EventArgs e)
    {
        // Explorer restarted: every notification icon is gone and must be added again.
        if (_disposed)
        {
            return;
        }

        _added = false;
        Show();
    }

    private bool OnWindowMessage(uint message, nuint wParam, nint lParam, out nint result)
    {
        result = 0;
        if (message != WindowSubclassHost.WmAppTrayIcon)
        {
            return false;
        }

        // NOTIFYICON_VERSION_4: LOWORD(lParam) = event, wParam = anchor point (x, y) in screen coordinates.
        var notification = (uint)(lParam & 0xFFFF);
        switch (notification)
        {
            case NinSelect:
            case NinKeySelect:
            case WmLButtonDblClk:
                Activated?.Invoke(this, EventArgs.Empty);
                break;

            case WmContextMenu:
                var x = unchecked((short)(wParam & 0xFFFF));
                var y = unchecked((short)((wParam >> 16) & 0xFFFF));
                ShowContextMenu(x, y);
                break;
        }

        return true;
    }

    private const uint TpmBottomAlign = 0x0020;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmNoNotify = 0x0080;
    private const uint TpmReturnCmd = 0x0100;

    private unsafe void ShowContextMenu(int x, int y)
    {
        var state = _menuStateProvider();
        var menu = PInvoke.CreatePopupMenu();
        if (menu.IsNull)
        {
            return;
        }

        try
        {
            AppendItem(menu, HeaderCommandId, state.Header, enabled: false);
            AppendSeparator(menu);
            AppendItem(menu, (uint)TrayCommand.PlayPause, Loc.Get(state.IsPlaying ? "Shell_Pause" : "Shell_Play"), enabled: state.HasTrack);
            AppendItem(menu, (uint)TrayCommand.Previous, Loc.Get("Shell_Previous"), enabled: state.HasTrack && state.CanGoPrevious);
            AppendItem(menu, (uint)TrayCommand.Next, Loc.Get("Shell_Next"), enabled: state.HasTrack && state.CanGoNext);
            AppendSeparator(menu);
            AppendItem(menu, (uint)TrayCommand.ToggleMiniPlayer, Loc.Get(state.IsMiniPlayer ? "Shell_ExitMiniPlayer" : "Shell_MiniPlayer"), enabled: state.CanToggleMiniPlayer);
            AppendItem(menu, (uint)TrayCommand.OpenWindow, Loc.Get("Shell_OpenApp"), enabled: true);
            AppendSeparator(menu);
            AppendItem(menu, (uint)TrayCommand.Quit, Loc.Get("Shell_Quit"), enabled: true);
            PInvoke.SetMenuDefaultItem(menu, (uint)TrayCommand.OpenWindow, 0);

            // Required so the menu closes when the user clicks elsewhere (KB135788).
            PInvoke.SetForegroundWindow(_host.Hwnd);
            var selected = PInvoke.TrackPopupMenuEx(
                menu,
                TpmReturnCmd | TpmRightButton | TpmNoNotify | TpmBottomAlign,
                x,
                y,
                _host.Hwnd,
                null);
            PInvoke.PostMessage(_host.Hwnd, WmNull, 0, 0);

            var commandId = selected.Value;
            if (commandId != 0 && commandId != HeaderCommandId && Enum.IsDefined(typeof(TrayCommand), commandId))
            {
                CommandInvoked?.Invoke(this, (TrayCommand)commandId);
            }
        }
        finally
        {
            PInvoke.DestroyMenu(menu);
        }
    }

    private static unsafe void AppendItem(HMENU menu, uint id, string text, bool enabled)
    {
        var flags = MENU_ITEM_FLAGS.MF_STRING;
        if (!enabled)
        {
            flags |= MENU_ITEM_FLAGS.MF_GRAYED;
        }

        fixed (char* textPtr = text)
        {
            PInvoke.AppendMenu(menu, flags, id, textPtr);
        }
    }

    private static unsafe void AppendSeparator(HMENU menu)
        => PInvoke.AppendMenu(menu, MENU_ITEM_FLAGS.MF_SEPARATOR, 0, (char*)null);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.RemoveHook(OnWindowMessage);
        _host.TaskbarCreated -= OnTaskbarCreated;
        Hide();
        NativeIcon.Destroy(ref _icon);
    }
}
