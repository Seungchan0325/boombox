using Boombox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Boombox.Views;

/// <summary>Compact Overlay content shown in the single MainWindow (no second window, no second swap chain).</summary>
public sealed partial class MiniPlayerView : UserControl
{
    public MiniPlayerView()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<PlayerBarViewModel>();
        Lyrics = App.CurrentApp.Services.GetRequiredService<LyricsViewModel>();
        InitializeComponent();

        // The mini player shows the sung line, so it counts as a lyrics consumer while on screen.
        Loaded += (_, _) => Lyrics.AttachView();
        Unloaded += (_, _) => Lyrics.DetachView();
    }

    public PlayerBarViewModel ViewModel { get; }
    public LyricsViewModel Lyrics { get; }

    /// <summary>Drag strip handed to <c>Window.SetTitleBar</c>.</summary>
    public UIElement TitleBarRegion => MiniTitleBarRegion;

    public event EventHandler? RestoreRequested;

    /// <summary>Disconnects x:Bind from the singleton view model so this view can be collected.</summary>
    public void ReleaseBindings() => Bindings.StopTracking();

    private void RestoreButton_Click(object sender, RoutedEventArgs e)
        => RestoreRequested?.Invoke(this, EventArgs.Empty);

    private void Volume_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        // Relative to the sender: the flyout is in its own window.
        var delta = e.GetCurrentPoint((UIElement)sender).Properties.MouseWheelDelta;
        if (delta != 0)
        {
            ViewModel.AdjustVolumeByDelta(delta > 0 ? 5 : -5);
            e.Handled = true;
        }
    }
}
