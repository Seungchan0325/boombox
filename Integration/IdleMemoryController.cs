using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.InnerTube.Streaming;
using Microsoft.UI.Dispatching;
using Windows.Win32;

namespace Boombox.Integration;

/// <summary>What the controller needs from the window; implemented by MainWindow.</summary>
public interface ITrayWindowHost
{
    void HideWindow();
    void ShowWindow();

    /// <summary>Stage 2: snapshot navigation and drop the shell's visual tree.</summary>
    void UnloadVisualTree();

    /// <summary>Leaving Stage 2: rebuild the shell from the snapshot.</summary>
    void RestoreVisualTree();
}

/// <summary>
/// Two-stage tray power saving (04-app-architecture.md §5.3, 02-native-playback.md §6.3).
/// Stage 1 hides the window and stops UI marshalling (restore &lt; 50 ms); after 60 s idle Stage 2
/// unloads the shell's visual tree and trims the working set. Audio, SMTC and toasts never depend
/// on the UI thread, so playback continues untouched.
/// </summary>
public sealed partial class IdleMemoryController : IIdleMemoryController, IDisposable
{
    private static readonly TimeSpan TrimDelay = TimeSpan.FromMilliseconds(750);

    private readonly UiActivityGate _uiGate;
    private readonly AcornimaJintDecipher _decipher;
    private readonly TrayLifecycle _lifecycle;
    private ITrayWindowHost? _host;
    private DispatcherQueueTimer? _stage2Timer;
    private DispatcherQueueTimer? _trimTimer;

    public IdleMemoryController(UiActivityGate uiGate, AcornimaJintDecipher decipher)
        : this(uiGate, decipher, null)
    {
    }

    public IdleMemoryController(UiActivityGate uiGate, AcornimaJintDecipher decipher, TimeSpan? stage2Delay)
    {
        _uiGate = uiGate;
        _decipher = decipher;
        _lifecycle = new TrayLifecycle(stage2Delay ?? ReadDelayOverride());
    }

    public WindowLifecycleState State => _lifecycle.State;
    public bool IsHiddenInTray => _lifecycle.IsHidden;
    public bool IsStage2Unloaded => _lifecycle.State == WindowLifecycleState.TrayStage2Unloaded;

    public event EventHandler<WindowLifecycleState>? StateChanged;

    public void Attach(ITrayWindowHost host, DispatcherQueue dispatcher)
    {
        _host = host;
        _stage2Timer = dispatcher.CreateTimer();
        _stage2Timer.IsRepeating = false;
        _stage2Timer.Tick += OnStage2TimerTick;

        _trimTimer = dispatcher.CreateTimer();
        _trimTimer.IsRepeating = false;
        _trimTimer.Interval = TrimDelay;
        _trimTimer.Tick += OnTrimTimerTick;
    }

    public void EnterTrayStage1()
    {
        if (_host is null || !_lifecycle.Hide(DateTimeOffset.UtcNow))
        {
            return;
        }

        _uiGate.Suspend();
        _host.HideWindow();

        if (_stage2Timer is not null)
        {
            _stage2Timer.Interval = _lifecycle.Stage2Delay;
            _stage2Timer.Start();
        }

        DiagLog.Write("Idle", $"Stage 1: window hidden, Stage 2 in {_lifecycle.Stage2Delay.TotalSeconds:0}s");
        StateChanged?.Invoke(this, _lifecycle.State);
    }

    public void RestoreFromTray()
    {
        if (_host is null)
        {
            return;
        }

        _stage2Timer?.Stop();
        _trimTimer?.Stop();
        var previous = _lifecycle.Restore();

        _uiGate.Resume();
        if (previous == WindowLifecycleState.TrayStage2Unloaded)
        {
            _host.RestoreVisualTree();
        }

        _host.ShowWindow();

        if (previous != WindowLifecycleState.Active)
        {
            DiagLog.Write("Idle", $"Restored from {previous}");
            StateChanged?.Invoke(this, _lifecycle.State);
        }
    }

    private void OnStage2TimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_host is null || !_lifecycle.ShouldEnterStage2(DateTimeOffset.UtcNow) || !_lifecycle.MarkStage2Unloaded())
        {
            return;
        }

        DiagLog.Write("Idle", "Stage 2: unloading visual tree");
        _host.UnloadVisualTree();
        StateChanged?.Invoke(this, _lifecycle.State);

        // Give XAML a moment to release the native elements before compacting.
        _trimTimer?.Start();
    }

    private void OnTrimTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (IsStage2Unloaded)
        {
            // The two script engines (~2 MB with their syntax trees) are rebuilt on the next
            // decipher in a few milliseconds; drop them before the collection.
            _decipher.ReleaseEngines();
            TrimWorkingSet();
        }
    }

    public static void TrimWorkingSet()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            PInvoke.K32EmptyWorkingSet(PInvoke.GetCurrentProcess());
            DiagLog.Write("Idle", $"Working set trimmed (managed heap {GC.GetTotalMemory(false) / 1024 / 1024} MB)");
        }
        catch (Exception ex)
        {
            DiagLog.Write("Idle", $"Trim failed: {ex.Message}");
        }
    }

    /// <summary>BOOMBOX_STAGE2_DELAY_SECONDS shortens the 60 s idle window for verification runs.</summary>
    private static TimeSpan? ReadDelayOverride()
    {
        var raw = Environment.GetEnvironmentVariable("BOOMBOX_STAGE2_DELAY_SECONDS");
        return int.TryParse(raw, out var seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;
    }

    /// <summary>Called when the window closes: after this, tray requests leave the window alone.</summary>
    public void Dispose()
    {
        _host = null;
        if (_stage2Timer is not null)
        {
            _stage2Timer.Stop();
            _stage2Timer.Tick -= OnStage2TimerTick;
        }

        if (_trimTimer is not null)
        {
            _trimTimer.Stop();
            _trimTimer.Tick -= OnTrimTimerTick;
        }
    }
}
