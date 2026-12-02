using Boombox.Core;
using Boombox.InnerTube.Streaming;

namespace Boombox.Playback;

/// <summary>
/// Gets the player script ready before the first song is played: loading it (the remembered one
/// right away, the current one checked in the background) and parsing it, which otherwise happen
/// after the first click. When the background check finds a newer script, that one is parsed too.
/// </summary>
public sealed class PlaybackWarmup
{
    // Let the home feed and the first page load first.
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(2);

    private readonly PlayerScriptProvider _scripts;
    private readonly AcornimaJintDecipher _decipher;
    private int _started;

    public PlaybackWarmup(PlayerScriptProvider scripts, AcornimaJintDecipher decipher)
    {
        _scripts = scripts;
        _decipher = decipher;
        _scripts.ScriptChanged += (_, bundle) => _ = Task.Run(() => Prepare(bundle, "new script"));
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
            _decipher.Prepare(bundle);
            PerfLog.Write("Warmup", $"{bundle.ScriptHash} ready ({reason}) in {PerfLog.Ms(start)}ms");
        }
        catch (Exception ex)
        {
            DiagLog.Write("Warmup", $"Prepare failed: {ex.Message}");
        }
    }
}
