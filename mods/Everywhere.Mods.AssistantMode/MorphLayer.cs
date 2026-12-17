using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Selects which endpoint owns the snapshot. Dragging retains the same surface throughout.
/// </summary>
public enum MorphFade
{
    Out,
    In,
    Hold,

    /// <summary>
    /// Keep the departing content at full opacity until the arriving window has painted.
    /// </summary>
    Handoff
}

/// <summary>
/// Animates the outline of a form independently of its contents. The bitmap always has its original logical
/// size. A changing rounded clip reveals or hides it at the shared anchor. A drag only updates a translation.
/// All calls belong to the UI thread. The caller owns the bitmap until the layer is cleared.
/// </summary>
public sealed class MorphLayer : Control
{
    private static readonly BoxShadows FallbackShadow = BoxShadows.Parse("0 5 18 0 #32000000");

    private readonly TranslateTransform _translation = new();
    private Bitmap? _snapshot;
    private Bitmap? _destination;
    private TimeSpan _lastFrame;
    internal int FrameCount { get; private set; }
    internal TimeSpan LongestInterval { get; private set; }
    private IBrush _background = Brushes.White;
    private IPen? _outline;
    private BoxShadows _shadow;
    private Rect _frame;
    private Rect _from;
    private Rect _to;
    private double _radius;
    private double _fromRadius;
    private double _toRadius;
    private MorphFade _fade;
    private double _elapsedFraction;
    private bool _isPrepared;
    private TaskCompletionSource? _completion;
    private TimeSpan _duration;
    private TimeSpan? _startedAt;
    private int _generation;

    /// <summary>
    /// Creates a passive layer. The stage hosts it on a canvas so its layout slot stays local to the animation.
    /// </summary>
    public MorphLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = false;
        RenderTransform = _translation;
    }

    /// <summary>
    /// Positions the first frame before hiding the source window.
    /// </summary>
    public void Prepare(Bitmap? snapshot, Rect from, double fromRadius, MorphFade fade)
    {
        CancelCurrent();
        _snapshot = snapshot;
        _destination = null;
        _from = _to = from;
        _fromRadius = _toRadius = fromRadius;
        _fade = fade;
        _background = ResolveBrush("PopupBackgroundColor") ?? Brushes.White;
        _outline = ResolveBrush("BorderColor") is { } border ? new Pen(border) : null;
        _shadow = this.TryFindResource("PopupShadow", ActualThemeVariant, out var value) && value is BoxShadows shadows ? shadows : FallbackShadow;
        _isPrepared = true;
        Width = from.Width;
        Height = from.Height;
        SetFrame(from, fromRadius, 0);
    }

    /// <summary>
    /// Crossfade two layouts at their original sizes inside one moving rounded clip.
    /// The caller retains both bitmaps until the stage has been cleared.
    /// </summary>
    internal void Reveal(Bitmap destination) => _destination = destination;

    /// <summary>
    /// Animates the frame from its current position, with no overshoot past the destination or screen edge.
    /// </summary>
    public Task PlayAsync(Rect to, double toRadius, TimeSpan duration)
    {
        if (!_isPrepared) return Task.CompletedTask;
        if (TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            CancelCurrent();
            return Task.CompletedTask;
        }

        CancelCurrent();
        _from = _frame;
        _fromRadius = _radius;
        _to = to;
        _toRadius = toRadius;
        FrameCount = 0;
        LongestInterval = default;
        Width = Math.Max(_from.Width, to.Width);
        Height = Math.Max(_from.Height, to.Height);
        if (duration <= TimeSpan.Zero || (_from == to && _fromRadius == toRadius))
        {
            SetFrame(to, toRadius, 1);
            return Task.CompletedTask;
        }

        _duration = duration;
        _startedAt = null;
        _completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var generation = _generation;
        topLevel.RequestAnimationFrame(timestamp => OnFrame(topLevel, generation, timestamp));
        return _completion.Task;
    }

    /// <summary>
    /// Follows a captured pointer without re-recording drawing operations.
    /// </summary>
    public void Track(Rect bounds)
    {
        if (!_isPrepared) return;

        _frame = bounds;
        MoveTo(bounds);
    }

    /// <summary>
    /// Releases the snapshot and completes any animation interrupted by closing the stage.
    /// </summary>
    public void Clear()
    {
        CancelCurrent();
        _isPrepared = false;
        _snapshot = null;
        _destination = null;
        InvalidateVisual();
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        if (!_isPrepared || _frame.Width <= 0 || _frame.Height <= 0) return;

        var rect = new Rect(_frame.Size);
        var frame = new RoundedRect(rect, Math.Min(_radius, Math.Min(rect.Width, rect.Height) / 2));
        context.DrawRectangle(_background, _outline, frame, _shadow);
        if (_destination is { } destination)
        {
            using (context.PushClip(frame))
            {
                if (_fade == MorphFade.Handoff)
                {
                    // In a moving shrink, follow the nearest shared edge even when the original
                    // chat and the dock do not intersect. Never stretch the message layouts.
                    if (_snapshot is { } chat) DrawAnchored(context, chat, rect);
                    using var incoming = context.PushOpacity(SmoothStep(0.15, 0.88, _elapsedFraction));
                    DrawAnchored(context, destination, rect);
                    return;
                }

                var reveal = SmoothStep(0, 0.72, _elapsedFraction);
                if (reveal > 0)
                {
                    using var alpha = context.PushOpacity(reveal);
                    context.DrawImage(destination, new Rect(destination.Size), new Rect(_to.Position - _frame.Position, destination.Size));
                }

                var remaining = 1 - SmoothStep(0.08, 0.68, _elapsedFraction);
                if (_snapshot is { } source && remaining > 0)
                {
                    using var alpha = context.PushOpacity(remaining);
                    context.DrawImage(source, new Rect(source.Size), new Rect(_from.Position - _frame.Position, source.Size));
                }
            }
            return;
        }

        if (_snapshot is not { } snapshot) return;

        var opacity = _fade switch
        {
            MorphFade.Out => 1d - SmoothStep(0.18, 0.96, _elapsedFraction),
            MorphFade.In => SmoothStep(0.06, 0.80, _elapsedFraction),
            _ => 1d
        };
        if (opacity <= 0.001) return;

        using (context.PushClip(frame))
        using (context.PushOpacity(opacity))
        {
            DrawAnchored(context, snapshot, rect);
        }
    }

    private void DrawAnchored(DrawingContext context, Bitmap snapshot, Rect rect)
    {
        var size = snapshot.Size;
        var x = (rect.Width - size.Width) * GetAnchor(_from.X, _from.Width, _to.X, _to.Width);
        var y = (rect.Height - size.Height) * GetAnchor(_from.Y, _from.Height, _to.Y, _to.Height);
        context.DrawImage(snapshot, new Rect(size), new Rect(new Point(x, y), size));
    }

    // The stationary edge is the natural pivot. A center dock retains its midpoint in both directions.
    private static double GetAnchor(double start, double size, double end, double endSize)
    {
        var delta = endSize - size;
        return Math.Abs(delta) < 0.5 ? 0 : Math.Clamp((start - end) / delta, 0, 1);
    }

    private void OnFrame(TopLevel topLevel, int generation, TimeSpan timestamp)
    {
        if (generation != _generation) return;

        _startedAt ??= timestamp;
        if (FrameCount > 0 && timestamp - _lastFrame > LongestInterval) LongestInterval = timestamp - _lastFrame;
        _lastFrame = timestamp;
        FrameCount++;
        var time = Math.Clamp((timestamp - _startedAt.Value) / _duration, 0, 1);
        var inverse = 1 - time;
        // A critically damped ease starts at rest and settles without overshooting the dock.
        var progress = _destination is null && _fade != MorphFade.Handoff ? 1 - inverse * inverse * inverse :
            (1 - (1 + 7 * time) * Math.Exp(-7 * time)) / (1 - 8 * Math.Exp(-7));
        SetFrame(time >= 1 ? _to : Lerp(_from, _to, progress), Lerp(_fromRadius, _toRadius, progress), time);
        if (time < 1)
        {
            topLevel.RequestAnimationFrame(next => OnFrame(topLevel, generation, next));
            return;
        }

        _completion?.TrySetResult();
        _completion = null;
    }

    private void SetFrame(Rect bounds, double radius, double progress)
    {
        var needsRedraw = _destination is not null || _fade != MorphFade.Hold || _frame.Size != bounds.Size || _radius != radius || progress == 0;
        _frame = bounds;
        _radius = radius;
        _elapsedFraction = progress;
        MoveTo(bounds);
        if (needsRedraw) InvalidateVisual();
    }

    private void MoveTo(Rect bounds)
    {
        _translation.X = bounds.X;
        _translation.Y = bounds.Y;
    }

    private void CancelCurrent()
    {
        _generation++;
        _completion?.TrySetResult();
        _completion = null;
    }

    private IBrush? ResolveBrush(string key)
    {
        if (!this.TryFindResource(key, ActualThemeVariant, out var value)) return null;

        return value switch
        {
            IBrush brush => brush,
            Color color => new ImmutableSolidColorBrush(color),
            _ => null
        };
    }

    private static double Lerp(double from, double to, double progress) => from + (to - from) * progress;

    private static Rect Lerp(Rect from, Rect to, double progress)
    {
        return new Rect(
            Lerp(from.X, to.X, progress),
            Lerp(from.Y, to.Y, progress),
            Lerp(from.Width, to.Width, progress),
            Lerp(from.Height, to.Height, progress));
    }

    private static double SmoothStep(double edge0, double edge1, double value)
    {
        var t = Math.Clamp((value - edge0) / (edge1 - edge0), 0d, 1d);
        return t * t * (3d - 2d * t);
    }
}
