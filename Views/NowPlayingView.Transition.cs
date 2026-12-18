using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace Boombox.Views;

/// <summary>The player bar's surface and cover, relative to the now-playing view.</summary>
public sealed record NowPlayingOrigin(Rect Surface, float CornerRadius, Rect Artwork, ImageSource? Image);

/// <summary>
/// Opening and closing: the player bar grows into the whole view while its cover travels to the
/// large one, and back. Runs on the compositor, so loading the view's content doesn't interrupt it.
/// Every animation starts from the current value, so it can be turned around halfway.
/// </summary>
public sealed partial class NowPlayingView
{
    private static readonly TimeSpan OpenDuration = TimeSpan.FromMilliseconds(520);
    private static readonly TimeSpan CloseDuration = TimeSpan.FromMilliseconds(420);

    // The bar and this view cross-fade while they're about the same size. That's longer when
    // closing, as the view slows down while it settles into the bar.
    private static readonly TimeSpan CrossFadeIn = TimeSpan.FromMilliseconds(80);

    // Moving any sooner would show two covers: this one, and the bar's through it.
    private static readonly TimeSpan OpenMoveDelay = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan CrossFadeOut = TimeSpan.FromMilliseconds(210);
    private static readonly TimeSpan ContentDelay = TimeSpan.FromMilliseconds(170);
    private static readonly TimeSpan ContentFadeIn = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan ContentFadeOut = TimeSpan.FromMilliseconds(140);

    // Lets the last frame reach the screen before the result is applied.
    private static readonly TimeSpan FinishMargin = TimeSpan.FromMilliseconds(40);
    private const float ContentOffset = 28;

    private RectangleClip? _clip;
    private DispatcherQueueTimer? _transitionTimer;
    private Action? _transitionCompleted;
    private Action? _startWhenLoaded;
    private Size _transitionSize;
    private bool _isOpening;

    /// <param name="getOrigin">Called once this view has its final layout.</param>
    /// <param name="completed">Called when the view covers everything. Not called if it closes first.</param>
    public void AnimateOpen(Func<NowPlayingOrigin> getOrigin, Action completed)
    {
        IsHitTestVisible = true;
        if (!new UISettings().AnimationsEnabled)
        {
            if (IsLoaded)
            {
                TakeTitleBar();
            }

            CancelTransition();
            ResetTransition();
            completed();
            return;
        }

        if (IsLoaded)
        {
            // Was closing.
            TakeTitleBar();
            CloseButton.Focus(FocusState.Programmatic);
            StartTransition(isOpening: true, getOrigin(), completed);
            return;
        }

        // Nothing to show until the layout is known.
        ElementCompositionPreview.GetElementVisual(this).Opacity = 0;
        _startWhenLoaded = () =>
        {
            UpdateLayout();
            StartTransition(isOpening: true, getOrigin(), completed);
        };
    }

    /// <param name="getOrigin">Null to close without an animation.</param>
    /// <param name="completed">Called when this view can be removed. Not called if it opens again first.</param>
    public void AnimateClose(Func<NowPlayingOrigin>? getOrigin, Action completed)
    {
        // Clicks go to the shell from here on.
        IsHitTestVisible = false;
        _startWhenLoaded = null;
        ReleaseTitleBar();
        if (getOrigin is null || !IsLoaded || !new UISettings().AnimationsEnabled)
        {
            CancelTransition();
            completed();
            return;
        }

        StartTransition(isOpening: false, getOrigin(), completed);
    }

    private void StartTransition(bool isOpening, NowPlayingOrigin origin, Action completed)
    {
        var root = ElementCompositionPreview.GetElementVisual(this);
        var compositor = root.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0), new Vector2(0, 1));
        var fade = compositor.CreateLinearEasingFunction();
        var duration = isOpening ? OpenDuration : CloseDuration;
        var full = new Rect(0, 0, ActualWidth, ActualHeight);
        if (origin.Surface.IsEmpty)
        {
            // The player bar couldn't be measured (being unloaded): fade in place instead.
            origin = origin with { Surface = full };
        }

        // Small windows show a small cover in the top bar instead.
        var isCompact = CompactHeader.Visibility == Visibility.Visible;
        FrameworkElement artwork = isCompact ? CompactArtwork : ArtworkFlight;
        var artworkVisual = ElementCompositionPreview.GetElementVisual(artwork);
        ElementCompositionPreview.SetIsTranslationEnabled(artwork, true);
        var (offset, scale) = GetArtworkStart(artwork, isCompact ? 1 : ArtworkHost.Scale.X, origin.Artwork);

        // A closing view that turns around already covers the bar.
        var moveDelay = isOpening && _clip is null ? OpenMoveDelay : TimeSpan.Zero;

        if (_clip is null)
        {
            var from = isOpening ? origin.Surface : full;

            // The radii can't be animated. Keeping the bar's matches the window's own rounded corners.
            var radius = new Vector2(origin.CornerRadius);
            _clip = compositor.CreateRectangleClip();
            _clip.Left = (float)from.Left;
            _clip.Top = (float)from.Top;
            _clip.Right = (float)from.Right;
            _clip.Bottom = (float)from.Bottom;
            _clip.TopLeftRadius = _clip.TopRightRadius = _clip.BottomLeftRadius = _clip.BottomRightRadius = radius;
            root.Clip = _clip;

            if (isOpening)
            {
                (isCompact ? CompactArtworkPreview : ArtworkPreview).Source = origin.Image;
                root.Opacity = 0;
                artworkVisual.Scale = new Vector3(scale, scale, 1);
                artworkVisual.Properties.InsertVector3("Translation", offset);
                foreach (var (element, slides) in GetFadingContent())
                {
                    var visual = ElementCompositionPreview.GetElementVisual(element);
                    visual.Opacity = 0;
                    if (slides)
                    {
                        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
                        visual.Properties.InsertVector3("Translation", new Vector3(0, ContentOffset, 0));
                    }
                }
            }
        }

        var to = isOpening ? full : origin.Surface;
        Animate(_clip, "Left", (float)to.Left, duration);
        Animate(_clip, "Top", (float)to.Top, duration);
        Animate(_clip, "Right", (float)to.Right, duration);
        Animate(_clip, "Bottom", (float)to.Bottom, duration);


        AnimateVector(artworkVisual, "Translation", isOpening ? Vector3.Zero : offset, duration, moveDelay);
        AnimateVector(artworkVisual, "Scale", isOpening ? Vector3.One : new Vector3(scale, scale, 1), duration, moveDelay);
        AnimateOpacity(root, isOpening ? 1 : 0, isOpening ? CrossFadeIn : CrossFadeOut, isOpening ? TimeSpan.Zero : duration - CrossFadeOut);

        foreach (var (element, slides) in GetFadingContent())
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var delay = isOpening ? ContentDelay : TimeSpan.Zero;
            AnimateOpacity(visual, isOpening ? 1 : 0, isOpening ? ContentFadeIn : ContentFadeOut, delay);
            if (slides)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(element, true);
                var slide = isOpening ? Vector3.Zero : new Vector3(0, ContentOffset, 0);
                AnimateVector(visual, "Translation", slide, isOpening ? ContentFadeIn : CloseDuration, delay);
            }
        }

        _isOpening = isOpening;
        _transitionSize = new Size(ActualWidth, ActualHeight);
        _transitionCompleted = completed;
        if (_transitionTimer is null)
        {
            _transitionTimer = DispatcherQueue.CreateTimer();
            _transitionTimer.IsRepeating = false;
            _transitionTimer.Tick += OnTransitionTimerTick;
        }

        _transitionTimer.Stop();
        _transitionTimer.Interval = moveDelay + duration + FinishMargin;
        _transitionTimer.Start();

        void Animate(CompositionObject target, string property, float value, TimeSpan time)
        {
            var animation = compositor.CreateScalarKeyFrameAnimation();
            animation.InsertKeyFrame(1, value, easing);
            animation.Duration = time;
            animation.DelayTime = moveDelay;
            target.StartAnimation(property, animation);
        }

        void AnimateOpacity(Visual target, float value, TimeSpan time, TimeSpan delay)
        {
            var animation = compositor.CreateScalarKeyFrameAnimation();
            animation.InsertKeyFrame(1, value, fade);
            animation.Duration = time;
            animation.DelayTime = delay;
            target.StartAnimation("Opacity", animation);
        }

        void AnimateVector(Visual target, string property, Vector3 value, TimeSpan time, TimeSpan delay)
        {
            var animation = compositor.CreateVector3KeyFrameAnimation();
            animation.InsertKeyFrame(1, value, easing);
            animation.Duration = time;
            animation.DelayTime = delay;
            target.StartAnimation(property, animation);
        }
    }

    /// <summary>
    /// The offset and scale that put the cover exactly over the player bar's.
    /// <paramref name="innerScale"/> is the cover's own scale around its center, e.g. while paused.
    /// </summary>
    private (Vector3 Offset, float Scale) GetArtworkStart(FrameworkElement artwork, float innerScale, Rect target)
    {
        // ActualOffset is the layout position, which the running animation doesn't change.
        // Detached (the view is torn down mid-transition) or no origin: no offset, nothing throws.
        if (target.IsEmpty || VisualTreeHelper.GetParent(artwork) is not UIElement parent)
        {
            return (Vector3.Zero, 1);
        }

        Point position;
        try
        {
            position = parent.TransformToVisual(this).TransformPoint(new Point(artwork.ActualOffset.X, artwork.ActualOffset.Y));
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException)
        {
            Boombox.Core.DiagLog.Write("NowPlaying", $"Artwork position unavailable: {ex.Message}");
            return (Vector3.Zero, 1);
        }

        var size = Math.Max(1, artwork.ActualSize.X);
        var scale = (float)target.Width / (size * innerScale);
        var inset = scale * size * (1 - innerScale) / 2;
        return (new Vector3((float)(target.X - position.X) - inset, (float)(target.Y - position.Y) - inset, 0), scale);
    }

    /// <summary>
    /// Everything except the cover, the backdrop and the close button, which takes over from the
    /// bar's open button in the same place.
    /// </summary>
    private (FrameworkElement Element, bool Slides)[] GetFadingContent() =>
    [
        (CompactTrackInfo, false),
        (TrackInfo, true),
        (LyricsPanel, true),
        (ControlsGrid, true)
    ];

    private void FinishTransitionIfResized(Size newSize)
    {
        // The animation's end points are only right for the size it started with.
        if (_transitionCompleted is not null && newSize != _transitionSize)
        {
            FinishTransition();
        }
    }

    private void FinishTransition()
    {
        var completed = _transitionCompleted;
        CancelTransition();
        if (_isOpening)
        {
            ResetTransition();
        }

        completed?.Invoke();
    }

    private void OnTransitionTimerTick(DispatcherQueueTimer sender, object args) => FinishTransition();

    private void CancelTransition()
    {
        if (_transitionTimer is { } timer)
        {
            // The timer isn't a XAML object, so the GC can't see the cycle through its handler back to
            // this view: a handler left on it kept every closed Now Playing view alive.
            timer.Stop();
            timer.Tick -= OnTransitionTimerTick;
            _transitionTimer = null;
        }

        _transitionCompleted = null;
        _startWhenLoaded = null;
    }

    /// <summary>The normal, fully open state, whatever size the view has from now on.</summary>
    private void ResetTransition()
    {
        var root = ElementCompositionPreview.GetElementVisual(this);
        root.StopAnimation("Opacity");
        root.Opacity = 1;
        root.Clip = null;
        _clip = null;

        foreach (var artwork in new FrameworkElement[] { ArtworkFlight, CompactArtwork })
        {
            var visual = ElementCompositionPreview.GetElementVisual(artwork);
            ElementCompositionPreview.SetIsTranslationEnabled(artwork, true);
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }

        foreach (var (element, slides) in GetFadingContent())
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1;
            if (slides)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(element, true);
                visual.StopAnimation("Translation");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
            }
        }

        ClearArtworkPreview();
    }

    private void ClearArtworkPreview()
    {
        ArtworkPreview.Source = null;
        CompactArtworkPreview.Source = null;
    }
}
