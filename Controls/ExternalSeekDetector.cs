using Boombox.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Controls;

/// <summary>
/// Seeks when a seek slider's value is set without pointer or key input (UI Automation's
/// RangeValue.SetValue: screen readers, voice control, test tools), which the slider's own pointer
/// release / key up handling never sees. Shared by the player bar and the Now Playing view.
/// </summary>
internal sealed class ExternalSeekDetector
{
    private readonly Slider _slider;
    private readonly PlayerBarViewModel _player;
    private int _request;

    public ExternalSeekDetector(Slider slider, PlayerBarViewModel player)
    {
        _slider = slider;
        _player = player;
    }

    /// <summary>An arrow / Page / Home / End key is held on the slider; its key up seeks.</summary>
    public bool IsKeyHeld { get; set; }

    public void OnValueChanged(double newValue)
    {
        if (!SeekSliderPolicy.IsExternalSeek(newValue, _player.PositionSeconds, _player.IsUserScrubbing, IsKeyHeld))
        {
            return;
        }

        // Decide once the input that caused this change (if any) has run its handlers: the slider
        // moves its value before ours see a press or a key. Only the latest set counts. The slider's
        // value itself isn't compared: a playback position update (every 250 ms) may have moved it
        // back already, which used to drop the seek.
        var request = ++_request;
        _slider.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (request == _request &&
                SeekSliderPolicy.IsExternalSeek(newValue, _player.PositionSeconds, _player.IsUserScrubbing, IsKeyHeld))
            {
                _ = _player.SeekToSecondsAsync(newValue);
            }
        });
    }
}
