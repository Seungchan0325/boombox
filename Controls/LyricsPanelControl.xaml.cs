using Boombox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Controls;

/// <summary>
/// Shows <see cref="LyricsViewModel"/>: synced lyrics, plain lyrics or a status message. Attaches to
/// the view model only while loaded, so lyrics are fetched and followed only when they can be seen.
/// </summary>
public sealed partial class LyricsPanelControl : UserControl
{
    public static readonly DependencyProperty IsLargeProperty = DependencyProperty.Register(
        nameof(IsLarge),
        typeof(bool),
        typeof(LyricsPanelControl),
        new PropertyMetadata(false, OnIsLargeChanged));

    private bool _isAttached;

    public LyricsPanelControl()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<LyricsViewModel>();
        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public LyricsViewModel ViewModel { get; }

    /// <summary>Now-playing sizing: larger text, and nothing but the lyrics.</summary>
    public bool IsLarge
    {
        get => (bool)GetValue(IsLargeProperty);
        set => SetValue(IsLargeProperty, value);
    }

    /// <summary>The source is credited in the side panel only.</summary>
    public static Visibility AttributionVisibility(string? text, bool isLarge)
        => string.IsNullOrEmpty(text) || isLarge ? Visibility.Collapsed : Visibility.Visible;

    private static void OnIsLargeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LyricsPanelControl control)
        {
            // Same weight as synced lyrics, but smaller: there's no current line to find.
            var isLarge = (bool)e.NewValue;
            control.PlainLyricsText.Style = (Style)Application.Current.Resources[
                isLarge ? "TitleTextBlockStyle" : "BodyTextBlockStyle"];
            control.PlainLyricsText.FontWeight = isLarge ? FontWeights.Bold : FontWeights.Normal;
            control.PlainLyricsText.FontSize = isLarge ? 26 : 14;
            control.PlainLyricsText.LineHeight = isLarge ? 42 : 24;
            control.PlainLyricsText.Padding = isLarge ? new Thickness(8, 40, 8, 80) : default;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isAttached)
        {
            return;
        }

        _isAttached = true;
        Bindings.Update();
        ViewModel.AttachView();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_isAttached)
        {
            return;
        }

        _isAttached = false;
        ViewModel.DetachView();

        // Stop listening to the singleton view model so an unloaded panel can be collected.
        Bindings.StopTracking();
    }
}
