using System.Diagnostics;
using Boombox.Core;
using Boombox.InnerTube.Streaming;
using Boombox.Integration;

namespace Boombox.Playback;

/// <summary>
/// Gets the player script ready before the first song is played: loading it (the remembered one
/// right away, the current one checked in the background) and parsing it, which otherwise happen
/// after the first click. After the first run the saved snippets are loaded instead, with no parse.
/// When the background check finds a newer script, that one is prepared too. While the window is
/// shown, the script engines are built too, so the first click doesn't load Jint; the tray's
/// Stage 2 drops them and they are built again when the window comes back.
/// </summary>
public sealed class PlaybackWarmup
{
    // Let the home feed and the first page load first.
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(2);

    private readonly PlayerScriptProvider _scripts;
    private readonly AcornimaJintDecipher _decipher;
    private readonly IdleMemoryController _idle;
    private int _started;

    public PlaybackWarmup(PlayerScriptProvider scripts, AcornimaJintDecipher decipher, IdleMemoryController idle)
    {
        _scripts = scripts;
        _decipher = decipher;
        _idle = idle;
        _scripts.ScriptChanged += (_, bundle) => _ = Task.Run(() => Prepare(bundle, "new script"));
        _idle.StateChanged += (_, state) =>
        {
            if (state == WindowLifecycleState.Active)
            {
                _ = Task.Run(() => WarmEngines("window shown"));
            }
        };
    }

    /// <summary>Runs once per process; later calls do nothing.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(StartDelay).ConfigureAwait(false);
                var bundle = await _scripts.GetCurrentAsync().ConfigureAwait(false);
                Prepare(bundle, "startup");
            }
            catch (Exception ex)
            {
                // Offline or YouTube unreachable: the first playback does the work instead.
                DiagLog.Write("Warmup", $"Failed: {ex.Message}");
            }
        });
    }

    private void Prepare(PlayerScriptBundle bundle, string reason)
    {
        try
        {
            var start = PerfLog.Start();
            var parsed = _decipher.Prepare(bundle);
            PerfLog.Write("Warmup", $"{bundle.ScriptHash} ready ({reason}) in {PerfLog.Ms(start)}ms");
            if (parsed)
            {
                ReleaseParseMemory();
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("Warmup", $"Prepare failed: {ex.Message}");
            return;
        }

        WarmEngines(reason);
    }

    /// <summary>
    /// Loads the prepared snippets into their engines. Not while the app is in the tray: nothing
    /// will be played from a click there soon, and Stage 2 would only drop them again.
    /// </summary>
    private void WarmEngines(string reason)
    {
        if (_idle.IsHiddenInTray)
        {
            return;
        }

        try
        {
            var start = PerfLog.Start();
            if (_decipher.WarmEngines())
            {
                PerfLog.Write("Warmup", $"engines ready ({reason}) in {PerfLog.Ms(start)}ms");
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("Warmup", $"Engine warmup failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Parsing base.js allocates ~100 MB of short-lived objects, and the GC keeps that memory
    /// committed afterwards. A compacting collection on this background thread gives it back.
    /// Only here: the playback path never collects, so a click doesn't wait for it.
    /// </summary>
    private static void ReleaseParseMemory()
    {
        var measure = PerfLog.IsEnabled;
        var (privateBefore, workingBefore) = measure ? ReadMemory() : default;

        var start = PerfLog.Start();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        var pauseMs = PerfLog.Ms(start);

        if (measure)
        {
            var (privateAfter, workingAfter) = ReadMemory();
            PerfLog.Write(
                "Warmup",
                $"GC after parse: {pauseMs}ms, private {ToMb(privateBefore)}->{ToMb(privateAfter)}MB, working set {ToMb(workingBefore)}->{ToMb(workingAfter)}MB");
        }
    }

    private static (long Private, long WorkingSet) ReadMemory()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return (process.PrivateMemorySize64, process.WorkingSet64);
    }

    private static long ToMb(long bytes) => bytes / (1024 * 1024);
}
