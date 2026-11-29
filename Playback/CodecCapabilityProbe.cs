using Windows.Media.Core;

namespace Boombox.Playback;

public sealed class CodecCapabilityProbe
{
    private readonly object _gate = new();
    private Task? _probeTask;
    private volatile bool _isOpusSupported;
    private volatile bool _disabledForSession;

    public bool IsOpusSupported => _isOpusSupported && !_disabledForSession;

    /// <summary>
    /// Runs the codec query once and shares the result with every caller. Callers that
    /// arrive while the query is in flight await the same task instead of reading the
    /// not-yet-populated default.
    /// </summary>
    public Task ProbeAsync(CancellationToken cancellationToken = default)
    {
        Task probe;
        lock (_gate)
        {
            probe = _probeTask ??= RunProbeAsync();
        }

        return cancellationToken.CanBeCanceled ? probe.WaitAsync(cancellationToken) : probe;
    }

    private async Task RunProbeAsync()
    {
        try
        {
            var query = new CodecQuery();
            var decoders = await query
                .FindAllAsync(CodecKind.Audio, CodecCategory.Decoder, CodecSubtypes.AudioFormatOpus)
                .AsTask()
                .ConfigureAwait(false);

            _isOpusSupported = decoders.Count > 0;
        }
        catch
        {
            _isOpusSupported = false;
        }
    }

    public void DisableOpusForSession()
    {
        _disabledForSession = true;
        lock (_gate)
        {
            _probeTask ??= Task.CompletedTask;
        }
    }
}
