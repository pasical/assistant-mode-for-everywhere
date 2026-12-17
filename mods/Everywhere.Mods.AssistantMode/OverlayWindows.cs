using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Everywhere.Interop;
using Everywhere.Mods.AssistantMode.HostIntegration;
using Everywhere.Views;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Places assistant windows through the host's overlay window role and synchronizes their first frames.
/// </summary>
/// <remarks>
/// <para>
/// Cross-platform assistant surfaces derive from <see cref="VisualElementOverlayWindow"/>, the host's role for its own
/// floating effect and picker windows. Each platform backend then treats it as an owned, borderless, floating
/// surface; in particular Hyprland floats only windows that carry one of the host's roles, and would otherwise tile
/// a small assistant window.
/// </para>
/// <para>
/// The host applies fixed native bounds when an overlay is configured while it is still passive and non-activating,
/// as its effect windows are. <see cref="Place"/> therefore configures the passive state first and only then switches
/// an interactive surface to its input policy, which is also how the ask overlay has been presented since its
/// first version.
/// </para>
/// </remarks>
public static class OverlayWindows
{
    /// <summary>
    /// The longest a caller waits for one rendered frame.
    /// </summary>
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan HandoffTimeout = TimeSpan.FromMilliseconds(80);

    /// <summary>
    /// Sizes and positions an overlay window at desktop bounds and applies its input policy. Call while the window
    /// is hidden.
    /// </summary>
    /// <param name="window">The window.</param>
    /// <param name="windowHelper">The host window helper.</param>
    /// <param name="bounds">The window bounds in platform desktop coordinates.</param>
    /// <param name="isInteractive">Whether the window accepts pointer input.</param>
    /// <param name="canActivate">Whether the window takes keyboard focus when shown.</param>
    /// <returns>The factor converting desktop coordinates to the window's device-independent pixels.</returns>
    public static double Place(Window window, IWindowHelper windowHelper, PixelRect bounds, bool isInteractive, bool canActivate)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = bounds.Position;
        // The native surface can still report its old DPI while moving between displays.
        var scale = window.Screens.ScreenFromBounds(bounds)?.Scaling ?? window.DesktopScaling;
        window.Width = bounds.Width / scale;
        window.Height = bounds.Height / scale;

        if (OperatingSystem.IsMacOS() && window.IsVisible)
        {
            // Resizing an already active AppKit window shifts its origin. Avoid resetting focus,
            // input mode and native layers when only its geometry changed.
            window.UpdateLayout();
            window.Position = bounds.Position;
            return scale;
        }

        window.ShowActivated = false;
        window.IsHitTestVisible = false;
        windowHelper.InitializeWindow(window);
        windowHelper.SetWindowProperties(window, WindowInputMode.NonActivating, hitTestVisible: false, WindowLayer.Overlay);
        if (isInteractive)
        {
            // On macOS, WindowLayer.Overlay maps to NSWindowLevel.ScreenSaver (1000), which covers the
            // system IME candidate bar (level 20) and intercepts candidate clicks behind AskOverlay and
            // AnswerWindow. Lowering to WindowLayer.Topmost (NSWindowLevel.Floating, 3 — the same level
            // the host ChatWindow uses when pinned) retains the CanJoinAllSpaces | FullScreenAuxiliary
            // space behavior configured above while keeping macOS IME windows above the assistant.
            windowHelper.SetWindowProperties(
                window,
                canActivate ? WindowInputMode.Normal : WindowInputMode.NonActivating,
                hitTestVisible: true,
                layer: OperatingSystem.IsMacOS() ? WindowLayer.Topmost : null);
            window.IsHitTestVisible = true;

            // Element probes must reach the application below an interactive assistant window.
            AutomationExclusion.Apply(window);
        }
        else if (OperatingSystem.IsMacOS())
        {
            // Keep the passive morph stage one level above interactive assistant windows (4 > 3),
            // still well below macOS IME candidate panels and the menu bar.
            windowHelper.SetWindowProperties(window, layer: WindowLayer.Topmost + 1);
        }

        window.ShowActivated = canActivate;
        window.Focusable = canActivate;
        return scale;
    }

    /// <summary>
    /// Maps an overlay at desktop bounds. On first show macOS constrains a borderless window to the working
    /// area. Resize first and move last, since changing the client height also moves the AppKit origin.
    /// </summary>
    public static void ShowAt(Window window, PixelRect bounds)
    {
        window.Show();
        if (!OperatingSystem.IsMacOS() && Math.Abs(window.Width * window.DesktopScaling - bounds.Width) < 0.5 &&
            Math.Abs(window.Height * window.DesktopScaling - bounds.Height) < 0.5) return;

        window.Width = bounds.Width / window.DesktopScaling;
        window.Height = bounds.Height / window.DesktopScaling;
        window.UpdateLayout();
        window.Position = bounds.Position;
    }

    /// <summary>
    /// Waits until a shown window's surface is mapped at its bounds. Platforms that map synchronously return at once.
    /// </summary>
    public static async Task WaitForPlacementAsync(Window window, PixelRect bounds)
    {
        // Let the first layout pass complete so the surface is mapped at its final size.
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);
        if (window.PlatformImpl?.TryGetFeature<IWindowPresentation>() is not { } presentation) return;

        try
        {
            await presentation.WaitForPlacementAsync(bounds);
        }
        catch (OperationCanceledException)
        {
            // Hiding the window cancels the pending presentation; callers check visibility afterwards.
        }
    }

    /// <summary>
    /// Completes after the window has rendered its next frame, or after <see cref="FrameTimeout"/> when the window
    /// renders nothing, such as while the platform has not mapped it yet.
    /// </summary>
    public static Task WaitForRenderedFrameAsync(TopLevel topLevel) => WaitForFrameAsync(topLevel, FrameTimeout);

    /// <summary>
    /// Bounds a purely visual handoff when a covered surface stops presenting frames. Screen capture
    /// keeps the longer wait, since capturing before the overlay is hidden would include its contents.
    /// </summary>
    public static Task WaitForHandoffAsync(TopLevel topLevel) => WaitForFrameAsync(topLevel, HandoffTimeout);

    private static async Task WaitForFrameAsync(TopLevel topLevel, TimeSpan timeout)
    {
        if (ElementComposition.GetElementVisual(topLevel) is not { } visual) return;

        // An animation callback precedes painting. Wait for the actual compositor hand-off.
        var frame = visual.Compositor.RequestCompositionBatchCommitAsync().Rendered;
        try
        {
            await frame.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            // A minimized or occluded surface may have no next frame.
        }
        catch (OperationCanceledException) when (!topLevel.IsVisible)
        {
            // Closing the window while waiting can cancel its last frame.
        }
    }

    /// <summary>
    /// Renders a laid-out visual in logical pixels, or returns <see langword="null"/>
    /// when the visual has no size or rendering fails.
    /// </summary>
    public static RenderTargetBitmap? Snapshot(Visual visual)
    {
        var size = visual.Bounds.Size;
        if (size.Width < 1 || size.Height < 1) return null;

        // The immediate renderer can apply the target DPI twice to nested content. A 1:1 logical
        // snapshot also avoids rasterizing four times as many pixels for a brief Retina transition.
        var pixelSize = new PixelSize((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height));
        var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
        try
        {
            bitmap.Render(visual);
            return bitmap;
        }
        catch (Exception)
        {
            bitmap.Dispose();
            return null;
        }
    }
}
