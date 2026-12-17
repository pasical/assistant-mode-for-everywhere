using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Everywhere.Interop;
using Everywhere.Views;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// A passive surface on which assistant forms morph into each other.
/// </summary>
/// <remarks>
/// <para>
/// A transition first shows the stage with a snapshot exactly over the window that is leaving, then hides that
/// window, plays the morph, shows the arriving window at the morph's end and finally hides the stage. Both real
/// windows therefore only change visibility, never size, while the user watches.
/// </para>
/// <para>
/// The stage never takes focus and passes all pointer input through, like the host's highlight effect windows.
/// One stage exists per screen and is reused across transitions. All members belong to the UI thread.
/// </para>
/// </remarks>
public sealed class TransitionStage : VisualElementOverlayWindow
{
    /// <summary>
    /// Gets the covered screen in platform desktop coordinates.
    /// </summary>
    public PixelRect ScreenBounds { get; }

    /// <summary>
    /// Gets the factor converting desktop coordinates to this window's device-independent pixels.
    /// </summary>
    public double Scale { get; private set; }

    private static readonly TimeSpan HandoffDuration = TimeSpan.FromMilliseconds(80);
    private readonly MorphLayer _layer = new();
    private bool _fadeAfterArrival;
    private readonly IWindowHelper _windowHelper;
    private PixelRect _surfaceBounds;
    private int _generation;

    /// <summary>
    /// Creates the stage for one screen. The window is configured but not shown.
    /// </summary>
    public TransitionStage(IWindowHelper windowHelper, PixelRect screenBounds)
    {
        ScreenBounds = screenBounds;
        _windowHelper = windowHelper;
        Content = new Canvas { Children = { _layer } };
    }

    /// <summary>
    /// Shows a frame over the leaving window and returns once the stage is on screen, so the leaving window can be
    /// hidden without a visible gap.
    /// </summary>
    /// <param name="snapshot">The leaving window's snapshot, owned by the caller until the transition ends.</param>
    /// <param name="from">The leaving window's bounds in desktop coordinates.</param>
    /// <param name="fromRadius">The leaving window's corner radius.</param>
    /// <param name="fade">How the snapshot fades during the morph.</param>
    /// <param name="to">Known destination, or null for a free drag across the display.</param>
    public async Task BeginAsync(Bitmap? snapshot, PixelRect from, double fromRadius, MorphFade fade, PixelRect? to)
    {
        var generation = ++_generation;
        // Keep a dock transition local. A full-screen Retina backing store is expensive to allocate and
        // composite, and only a free drag needs to travel outside the union of the two endpoints.
        var surface = ScreenBounds;
        if (to is { } target)
        {
            var union = from.Union(target);
            var pad = (int)Math.Ceiling(32 * (Screens.ScreenFromBounds(ScreenBounds)?.Scaling ?? DesktopScaling));
            surface = new PixelRect(union.X - pad, union.Y - pad, union.Width + 2 * pad, union.Height + 2 * pad).Intersect(ScreenBounds);
        }

        if (surface.Width <= 0 || surface.Height <= 0) surface = ScreenBounds;
        if (_surfaceBounds != surface || Scale != DesktopScaling)
        {
            _surfaceBounds = surface;
            Scale = OverlayWindows.Place(this, _windowHelper, surface, isInteractive: false, canActivate: false);
        }

        // Hold the snapshot through the first paint in either direction between chat and answer.
        // Other expansions can also have a slow first layout. Preserve their original motion.
        var expanding = fade == MorphFade.Out && to is { } end &&
            end.Width >= from.Width && end.Height >= from.Height && end.Size != from.Size;
        _fadeAfterArrival = expanding || fade == MorphFade.Handoff;
        _layer.Transitions = null;
        _layer.Opacity = 1;
        _layer.Prepare(snapshot, ToLocal(from), fromRadius, expanding ? MorphFade.Hold : fade);
        if (!IsVisible)
        {
            OverlayWindows.ShowAt(this, surface);
            _windowHelper.RaiseWindow(this);
            await OverlayWindows.WaitForPlacementAsync(this, surface);
        }
        else
        {
            // Another assistant window may have been shown above the stage since it appeared.
            _windowHelper.RaiseWindow(this);
        }

        if (generation == _generation) await OverlayWindows.WaitForHandoffAsync(this);
    }

    /// <summary>
    /// Let the destination become visible inside the moving clip instead of swapping windows at the end.
    /// </summary>
    internal void Reveal(Bitmap destination)
    {
        _layer.Reveal(destination);
        _fadeAfterArrival = false;
    }

    internal int FrameCount => _layer.FrameCount;
    internal TimeSpan LongestInterval => _layer.LongestInterval;

    /// <summary>
    /// Morphs the frame to its destination.
    /// </summary>
    public async Task MorphAsync(PixelRect to, double toRadius, TimeSpan duration)
    {
        // A target display can disappear or stop its frame clock during a drag or space change.
        var generation = _generation;
        var target = ToLocal(to);
        try
        {
            await _layer.PlayAsync(target, toRadius, duration).WaitAsync(duration + TimeSpan.FromMilliseconds(150));
        }
        catch (TimeoutException) when (generation == _generation)
        {
            await _layer.PlayAsync(target, toRadius, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Moves the frame immediately, while a window is dragged to another slot.
    /// </summary>
    public void Track(PixelRect bounds) => _layer.Track(ToLocal(bounds));

    /// <summary>
    /// Hides the stage once the arriving window has rendered over it.
    /// </summary>
    /// <param name="arriving">The window shown at the morph's end, or <see langword="null"/> when nothing arrives.</param>
    public async Task EndAsync(Window? arriving)
    {
        var generation = _generation;
        if (arriving is { IsVisible: true })
        {
            // The arriving window waited for its own placement when it was shown; one more frame puts its content on
            // screen before the stage's copy disappears.
            await OverlayWindows.WaitForHandoffAsync(arriving);
            if (generation == _generation && _fadeAfterArrival && arriving.IsVisible)
            {
                _layer.Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = HandoffDuration }];
                _layer.Opacity = 0;
                await Task.Delay(HandoffDuration);
            }
        }

        // A newer transition has taken over the stage.
        if (generation != _generation) return;

        _layer.Clear();
        Hide();
    }

    /// <summary>
    /// Cancels a drag whose source display or native surface disappeared.
    /// </summary>
    public void Abort()
    {
        _generation++;
        _layer.Clear();
        Hide();
    }

    private Rect ToLocal(PixelRect bounds) => AssistantLayout.ToLocal(bounds, _surfaceBounds, Scale);

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        _generation++;
        _layer.Clear();
        base.OnClosed(e);
    }

    /// <inheritdoc />
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        // The overlay base class rejects user-initiated closing; the controller closes the stage programmatically.
        if (e.IsProgrammatic) e.Cancel = false;
    }
}
