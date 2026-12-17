using Avalonia;
using Avalonia.Controls;
using Everywhere.Interop;
using Everywhere.Views;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Holds the assistant collapsed into a capsule at one of the six slots while the user works elsewhere.
/// </summary>
/// <remarks>
/// The capsule accepts pointer input but never takes focus, so it does not steal the keyboard from the application
/// the user returned to. Tapping it restores the window it came from, dragging docks it at another slot, and its
/// close action ends the assistant.
/// </remarks>
public sealed class CapsuleWindow : VisualElementOverlayWindow
{
    /// <summary>
    /// Gets the presented capsule.
    /// </summary>
    public CapsuleView View { get; }

    /// <summary>
    /// Gets the gesture that reports drags on the capsule, which dock it elsewhere.
    /// </summary>
    public DockDragGesture DragGesture { get; }

    /// <summary>
    /// Gets the bounds the window was last placed at, in platform desktop coordinates.
    /// </summary>
    public PixelRect PanelBounds { get; private set; }

    /// <summary>
    /// Occurs when the capsule is tapped.
    /// </summary>
    public event EventHandler? RestoreRequested;

    /// <summary>
    /// Occurs when the capsule's close action is clicked.
    /// </summary>
    public event EventHandler? CloseRequested;

    private readonly IWindowHelper _windowHelper;

    /// <summary>
    /// Creates the window. It is configured by <see cref="PlaceAt"/> and shown by <see cref="PresentAsync"/>.
    /// </summary>
    public CapsuleWindow(IWindowHelper windowHelper)
    {
        _windowHelper = windowHelper;
        View = new CapsuleView
        {
            Width = double.NaN,
            Height = double.NaN,
            RenderTransformOrigin = RelativePoint.Center,
            HandleBodyTapInternally = false
        };
        Content = View;
        DragGesture = new DockDragGesture(View.DragHandle);
        DragGesture.Tapped += (_, _) => RestoreRequested?.Invoke(this, EventArgs.Empty);
        View.CloseClicked += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Sizes and positions the hidden window at desktop bounds.
    /// </summary>
    public void PlaceAt(PixelRect bounds)
    {
        OverlayWindows.Place(this, _windowHelper, bounds, isInteractive: true, canActivate: false);
        PanelBounds = bounds;
    }

    /// <summary>
    /// Shows the capsule at the exact size reached by the transition.
    /// </summary>
    public async Task PresentAsync()
    {
        OverlayWindows.ShowAt(this, PanelBounds);
        _windowHelper.RaiseWindow(this);
        await OverlayWindows.WaitForPlacementAsync(this, PanelBounds);
    }

    /// <inheritdoc />
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        // The overlay base class rejects user-initiated closing; the controller closes the window programmatically.
        if (e.IsProgrammatic) e.Cancel = false;
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        DragGesture.Dispose();
        base.OnClosed(e);
    }
}
