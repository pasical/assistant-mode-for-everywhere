using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Turns pointer gestures on a handle into either a tap or a dock drag with desktop pointer positions.
/// </summary>
/// <remarks>
/// <para>
/// Capturing the pointer on press guarantees that every touch or click on the handle resolves to either
/// <see cref="Tapped"/> (movement below <see cref="LassoCanvas.DragThreshold"/>) or a dock drag
/// (<see cref="Started"/>/<see cref="Moved"/>/<see cref="Completed"/>), eliminating the dead zone between Avalonia's
/// smaller built-in tap threshold and the drag threshold and preventing missed releases when a finger rolls slightly
/// past a narrow capsule edge.
/// </para>
/// <para>
/// Presses handled by buttons inside the handle never enter this gesture. All members belong to the UI thread.
/// </para>
/// </remarks>
public sealed class DockDragGesture : IDisposable
{
    /// <summary>
    /// Occurs when a press on the handle is released without crossing the drag threshold.
    /// </summary>
    public event EventHandler? Tapped;

    /// <summary>
    /// Occurs when the pointer has travelled far enough to start a drag, with the pressed desktop position.
    /// </summary>
    public event EventHandler<PixelPoint>? Started;

    /// <summary>
    /// Occurs for every pointer motion during a drag, with the desktop position.
    /// </summary>
    public event EventHandler<PixelPoint>? Moved;

    /// <summary>
    /// Occurs when a drag ends, with the released desktop position.
    /// </summary>
    public event EventHandler<PixelPoint>? Completed;

    private readonly Control _handle;
    private IPointer? _pointer;
    private Point _pressedAt;
    private Point _lastPosition;
    private bool _isDragging;

    /// <summary>
    /// Observes a handle until disposed.
    /// </summary>
    public DockDragGesture(Control handle)
    {
        _handle = handle;
        handle.AddHandler(InputElement.PointerPressedEvent, HandlePressed, RoutingStrategies.Bubble);
        handle.AddHandler(InputElement.PointerMovedEvent, HandleMoved, RoutingStrategies.Bubble);
        handle.AddHandler(InputElement.PointerReleasedEvent, HandleReleased, RoutingStrategies.Bubble);
        handle.AddHandler(InputElement.PointerCaptureLostEvent, HandleCaptureLost, RoutingStrategies.Bubble);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _handle.RemoveHandler(InputElement.PointerPressedEvent, HandlePressed);
        _handle.RemoveHandler(InputElement.PointerMovedEvent, HandleMoved);
        _handle.RemoveHandler(InputElement.PointerReleasedEvent, HandleReleased);
        _handle.RemoveHandler(InputElement.PointerCaptureLostEvent, HandleCaptureLost);
        if (_pointer?.Captured == _handle) _pointer.Capture(null);
        _pointer = null;
        _isDragging = false;
    }

    private void HandlePressed(object? sender, PointerPressedEventArgs e)
    {
        // A second finger must not steal an active capture from the first one.
        if (e.Handled || _isDragging || _pointer?.Captured == _handle) return;
        if (e.Pointer.Type != PointerType.Touch && !e.GetCurrentPoint(_handle).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null) return;

        _pointer = e.Pointer;
        _pressedAt = e.GetPosition(_handle);
        _lastPosition = _pressedAt;
        _isDragging = false;
        e.Pointer.Capture(_handle);
        e.Handled = true;
    }

    private void HandleMoved(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _pointer)) return;

        var position = e.GetPosition(_handle);
        _lastPosition = position;
        if (!_isDragging)
        {
            var offset = position - _pressedAt;
            if (Math.Sqrt(offset.X * offset.X + offset.Y * offset.Y) < LassoCanvas.DragThreshold) return;

            _isDragging = true;
            Started?.Invoke(this, ToDesktop(_pressedAt));
        }

        Moved?.Invoke(this, ToDesktop(position));
        e.Handled = true;
    }

    private void HandleReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _pointer)) return;

        var wasDragging = _isDragging;
        var position = e.GetPosition(_handle);
        _pointer = null;
        _isDragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (wasDragging)
        {
            Completed?.Invoke(this, ToDesktop(position));
        }
        else if (((Vector)(position - _pressedAt)).Length < LassoCanvas.DragThreshold)
        {
            Tapped?.Invoke(this, EventArgs.Empty);
        }
    }

    private void HandleCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _pointer)) return;

        var wasDragging = _isDragging;
        _pointer = null;
        _isDragging = false;
        if (wasDragging) Completed?.Invoke(this, ToDesktop(_lastPosition));
    }

    private PixelPoint ToDesktop(Point position) =>
        TopLevel.GetTopLevel(_handle) is { } topLevel && _handle.TranslatePoint(position, topLevel) is { } local ?
            topLevel.PointToScreen(local) :
            default;
}
