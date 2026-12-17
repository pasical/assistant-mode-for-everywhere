using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Receives pointer input on the overlay's empty space: a tap dismisses, and a drag draws a glowing lasso whose
/// closed outline is reported when the pointer is released.
/// </summary>
/// <remarks>
/// The canvas lies below the subject markers and the input, so it only sees input that missed them. Only the first
/// pointer draws; other touches are ignored until it is released. All members belong to the UI thread.
/// </remarks>
public sealed class LassoCanvas : Control
{
    /// <summary>
    /// Defines the <see cref="StrokeColor"/> property.
    /// </summary>
    public static readonly StyledProperty<Color> StrokeColorProperty =
        AvaloniaProperty.Register<LassoCanvas, Color>(nameof(StrokeColor), Colors.White);

    /// <summary>
    /// Gets or sets the lasso's color. The glow uses the same color at a lower opacity.
    /// </summary>
    public Color StrokeColor
    {
        get => GetValue(StrokeColorProperty);
        set => SetValue(StrokeColorProperty, value);
    }

    /// <summary>
    /// The distance a pointer must travel before a press becomes a lasso rather than a tap.
    /// </summary>
    public const double DragThreshold = 12d;

    /// <summary>
    /// The smallest lasso, measured by the shorter side of its bounds, that is reported as a region.
    /// </summary>
    public const double MinimumRegionSize = 24d;

    private const double MinimumPointDistance = 3d;
    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(320);

    /// <summary>
    /// Occurs when a press on empty space is released without drawing.
    /// </summary>
    public event EventHandler? BackgroundTapped;

    /// <summary>
    /// Occurs when a drag starts drawing a lasso.
    /// </summary>
    public event EventHandler? LassoStarted;

    /// <summary>
    /// Occurs when a lasso ends, with its closed outline in this control's coordinates, or an empty list when the
    /// drawn shape was too small to mean a region.
    /// </summary>
    public event EventHandler<IReadOnlyList<Point>>? LassoCompleted;

    private readonly List<Point> _points = [];
    private IPointer? _pointer;
    private Point _pressedAt;
    private bool _isDrawing;
    private bool _isClosed;
    private double _opacity = 1d;
    private int _fadeGeneration;
    private StreamGeometry? _geometry;
    private static readonly ImmutablePen CenterStroke = CreateStroke(Colors.White, 0.95, 3);
    private ImmutablePen? _outerStroke;
    private ImmutablePen? _innerStroke;
    private ImmutableSolidColorBrush? _fill;

    /// <summary>
    /// Creates a canvas that receives input across its whole area.
    /// </summary>
    public LassoCanvas()
    {
        ClipToBounds = false;
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        // A transparent fill makes the whole area hit-testable.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (_points.Count < 2 || _opacity <= 0) return;

        var geometry = _geometry ??= CreateGeometry();
        var color = StrokeColor;
        if (_fill?.Color != color)
        {
            _fill = new ImmutableSolidColorBrush(color, 0.12);
            _outerStroke = CreateStroke(color, 0.22, 18);
            _innerStroke = CreateStroke(color, 0.45, 9);
        }

        using (context.PushOpacity(_opacity))
        {
            if (_isClosed) context.DrawGeometry(_fill, null, geometry);
            context.DrawGeometry(null, _outerStroke, geometry);
            context.DrawGeometry(null, _innerStroke, geometry);
            context.DrawGeometry(null, CenterStroke, geometry);
        }
    }

    private StreamGeometry CreateGeometry()
    {
        var geometry = new StreamGeometry();
        using (var stream = geometry.Open())
        {
            // Curving through the midpoints rounds off the corners between sampled points.
            stream.BeginFigure(_points[0], isFilled: _isClosed);
            for (var index = 1; index < _points.Count - 1; index++)
            {
                var point = _points[index];
                var next = _points[index + 1];
                stream.QuadraticBezierTo(point, new Point((point.X + next.X) / 2, (point.Y + next.Y) / 2));
            }

            stream.LineTo(_points[^1]);
            stream.EndFigure(_isClosed);
        }

        return geometry;
    }

    /// <summary>
    /// Reuse the final geometry until the fade ends or another stroke takes its place.
    /// </summary>
    public void FadeOut()
    {
        if (_points.Count < 2 || TopLevel.GetTopLevel(this) is not { } topLevel) return;

        var generation = ++_fadeGeneration;
        TimeSpan? start = null;
        topLevel.RequestAnimationFrame(OnFrame);
        void OnFrame(TimeSpan timestamp)
        {
            if (generation != _fadeGeneration) return;

            start ??= timestamp;
            var progress = (timestamp - start.Value) / FadeDuration;
            _opacity = Math.Clamp(1d - progress, 0, 1);
            if (progress < 1) topLevel.RequestAnimationFrame(OnFrame);
            else
            {
                _geometry = null;
                _points.Clear();
            }

            InvalidateVisual();
        }
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _fadeGeneration++;
        _points.Clear();
        _geometry = null;
        _pointer = null;
        _isDrawing = false;
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_pointer is not null || e.Handled) return;
        if (e.Pointer.Type != PointerType.Touch && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        _pointer = e.Pointer;
        _pressedAt = e.GetPosition(this);
        _isDrawing = false;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!ReferenceEquals(e.Pointer, _pointer)) return;

        var position = e.GetPosition(this);
        if (!_isDrawing)
        {
            var offset = position - _pressedAt;
            if (Math.Sqrt(offset.X * offset.X + offset.Y * offset.Y) < DragThreshold) return;

            _isDrawing = true;
            _isClosed = false;
            _opacity = 1d;
            _fadeGeneration++;
            _geometry = null;
            _points.Clear();
            _points.Add(_pressedAt);
            LassoStarted?.Invoke(this, EventArgs.Empty);
        }

        // Moves are coalesced per frame; the intermediate points keep a fast stroke round on a slow renderer.
        var isChanged = false;
        foreach (var point in e.GetIntermediatePoints(this))
        {
            var last = _points[^1];
            var next = point.Position;
            if (Math.Abs(next.X - last.X) + Math.Abs(next.Y - last.Y) < MinimumPointDistance) continue;

            _points.Add(next);
            isChanged = true;
        }

        if (isChanged)
        {
            _geometry = null;
            InvalidateVisual();
        }
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!ReferenceEquals(e.Pointer, _pointer)) return;

        _pointer = null;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (!_isDrawing)
        {
            if (((Vector)(e.GetPosition(this) - _pressedAt)).Length < DragThreshold) BackgroundTapped?.Invoke(this, EventArgs.Empty);
            return;
        }

        _isDrawing = false;
        _isClosed = true;
        _geometry = null;
        var last = e.GetPosition(this);
        if (((Vector)(last - _points[^1])).Length >= MinimumPointDistance) _points.Add(last);
        InvalidateVisual();
        var origin = _points[0];
        var left = origin.X;
        var right = origin.X;
        var top = origin.Y;
        var bottom = origin.Y;
        // A diagonal swipe also has a large bounding box. Measure the largest swept area from the
        // first point so the second loop of a figure eight cannot cancel the first.
        var twiceArea = 0d;
        var largestDoubleArea = 0d;
        var previous = origin;
        foreach (var point in _points)
        {
            left = Math.Min(left, point.X);
            right = Math.Max(right, point.X);
            top = Math.Min(top, point.Y);
            bottom = Math.Max(bottom, point.Y);
            twiceArea += (previous.X - origin.X) * (point.Y - origin.Y) - (point.X - origin.X) * (previous.Y - origin.Y);
            largestDoubleArea = Math.Max(largestDoubleArea, Math.Abs(twiceArea));
            previous = point;
        }

        var isRegion = Math.Min(right - left, bottom - top) >= MinimumRegionSize && largestDoubleArea >= MinimumRegionSize * MinimumRegionSize;
        LassoCompleted?.Invoke(this, isRegion ? _points.ToList() : []);
    }

    /// <inheritdoc />
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (!ReferenceEquals(e.Pointer, _pointer)) return;

        _pointer = null;
        if (!_isDrawing) return;

        _isDrawing = false;
        _geometry = null;
        _points.Clear();
        InvalidateVisual();
        LassoCompleted?.Invoke(this, []);
    }

    private static ImmutablePen CreateStroke(Color color, double opacity, double thickness) =>
        new(new ImmutableSolidColorBrush(color, opacity), thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
}
