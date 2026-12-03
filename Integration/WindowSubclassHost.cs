using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;

namespace Boombox.Integration;

/// <summary>A message hook: return true (and set <paramref name="result"/>) to swallow the message.</summary>
public delegate bool WindowMessageHook(uint message, nuint wParam, nint lParam, out nint result);

/// <summary>
/// The one <c>SetWindowSubclass</c> on the MainWindow HWND (04-app-architecture.md §5.1). Tray
/// callbacks, thumbnail toolbar <c>WM_COMMAND</c>s and the shell's <c>TaskbarCreated</c> /
/// <c>TaskbarButtonCreated</c> broadcasts are all routed from here.
/// </summary>
public sealed partial class WindowSubclassHost : IDisposable
{
    /// <summary>Tray icon callback message (<c>WM_APP + 1</c>).</summary>
    public const uint WmAppTrayIcon = 0x8000 + 1;

    private const uint WmNcDestroy = 0x0082;
    private const nuint SubclassId = 0xB00B;

    private readonly SUBCLASSPROC _subclassProc;
    private readonly List<WindowMessageHook> _hooks = [];
    private bool _attached;

    public WindowSubclassHost(nint hwnd)
    {
        Hwnd = new HWND(hwnd);
        TaskbarCreatedMessage = PInvoke.RegisterWindowMessage("TaskbarCreated");
        TaskbarButtonCreatedMessage = PInvoke.RegisterWindowMessage("TaskbarButtonCreated");

        // Keep the delegate in a field: the native side holds only a function pointer.
        _subclassProc = SubclassProc;
        _attached = PInvoke.SetWindowSubclass(Hwnd, _subclassProc, SubclassId, 0);
        Core.DiagLog.Write("Shell", $"SetWindowSubclass attached={_attached}");
    }

    internal HWND Hwnd { get; }
    public uint TaskbarCreatedMessage { get; }
    public uint TaskbarButtonCreatedMessage { get; }

    /// <summary>explorer.exe (re)started: tray icons must be added again.</summary>
    public event EventHandler? TaskbarCreated;

    /// <summary>The window's taskbar button exists (first show, show after hide, Explorer restart).</summary>
    public event EventHandler? TaskbarButtonCreated;

    public void AddHook(WindowMessageHook hook) => _hooks.Add(hook);

    public void RemoveHook(WindowMessageHook hook) => _hooks.Remove(hook);

    private LRESULT SubclassProc(HWND hWnd, uint uMsg, WPARAM wParam, LPARAM lParam, nuint uIdSubclass, nuint dwRefData)
    {
        try
        {
            if (uMsg == TaskbarCreatedMessage && uMsg != 0)
            {
                TaskbarCreated?.Invoke(this, EventArgs.Empty);
            }
            else if (uMsg == TaskbarButtonCreatedMessage && uMsg != 0)
            {
                TaskbarButtonCreated?.Invoke(this, EventArgs.Empty);
            }
            else if (uMsg == WmNcDestroy)
            {
                Detach();
            }
            else
            {
                for (var i = 0; i < _hooks.Count; i++)
                {
                    if (_hooks[i](uMsg, wParam.Value, lParam.Value, out var result))
                    {
                        return new LRESULT(result);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Never let a managed exception unwind through the native window procedure.
            Core.DiagLog.Write("Shell", $"Subclass hook failed for msg 0x{uMsg:X4}: {ex.Message}");
        }

        return PInvoke.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void Detach()
    {
        if (_attached)
        {
            _attached = false;
            PInvoke.RemoveWindowSubclass(Hwnd, _subclassProc, SubclassId);
        }
    }

    public void Dispose()
    {
        _hooks.Clear();
        Detach();
    }
}
