using Windows.Media.Core;

namespace Boombox.Playback;

public sealed class CodecCapabilityProbe
{
    private volatile bool _probed;
    private volatile bool _isOpusSupported;

    public bool IsOpusSupported => _isOpusSupported;

    public async Task ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (_probed)
        {
            return;
        }

        try
        {
            var query = new CodecQuery();
            var decoders = await query
                .FindAllAsync(CodecKind.Audio, CodecCategory.Decoder, CodecSubtypes.AudioFormatOpus)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);

            _isOpusSupported = decoders.Count > 0;
        }
        catch
        {
            _isOpusSupported = false;
        }
        finally
        {
            _probed = true;
        }
    }

    public void DisableOpusForSession()
    {
        _isOpusSupported = false;
        _probed = true;
    }
}
