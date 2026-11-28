using Boombox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Boombox.Controls;

public sealed partial class PlayerBarControl : UserControl
{
    public PlayerBarViewModel ViewModel { get; }
    public ShellViewModel Shell { get; }

    public PlayerBarControl()
    {
        var services = App.CurrentApp.Services;
        ViewModel = services.GetRequiredService<PlayerBarViewModel>();
        Shell = services.GetRequiredService<ShellViewModel>();

        InitializeComponent();

        SeekSlider.AddHandler(PointerPressedEvent, new PointerEventHandler(SeekSlider_PointerPressed), handledEventsToo: true);
        SeekSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(SeekSlider_PointerReleased), handledEventsToo: true);
        SeekSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(SeekSlider_PointerCaptureLost), handledEventsToo: true);
    }

    private void SeekSlider_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        ViewModel.BeginScrub();
    }

    private void SeekSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        ViewModel.PreviewScrub(e.NewValue);
    }

    private async void SeekSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        await ViewModel.CommitScrubAsync(SeekSlider.Value);
    }

    private async void SeekSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        await ViewModel.CommitScrubAsync(SeekSlider.Value);
    }

    private async void SeekSlider_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down
            or VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Home or VirtualKey.End)
        {
            await ViewModel.SeekToSecondsAsync(SeekSlider.Value);
        }
    }

    private void VolumeControl_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        ViewModel.AdjustVolumeByDelta(delta > 0 ? 5.0 : -5.0);
        e.Handled = true;
    }
}
