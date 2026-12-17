using Avalonia;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Computes where assistant forms dock and how large they are. All rectangles share one coordinate space, either
/// device-independent pixels of one screen or platform desktop pixels; callers convert at their window boundary.
/// </summary>
/// <remarks>
/// Every assistant form docks at one of the six <see cref="AssistantPlacement"/> slots of the screen's effective
/// working area, which is the working area minus any on-screen keyboard. Sizes derive from that area alone, so a
/// form keeps a predictable size on one screen and adapts when the keyboard or the screen changes.
/// </remarks>
public static class AssistantLayout
{
    /// <summary>
    /// The distance between a docked form and the edges of the working area.
    /// </summary>
    public const double EdgeMargin = 16d;

    /// <summary>
    /// The corner radius of the ask card and the answer window, which morph into each other.
    /// </summary>
    public const double PanelCornerRadius = 24d;

    /// <summary>
    /// Side of the square occupied by Evy in both the ask card and the capsule.
    /// </summary>
    public const double AvatarSize = 30;

    /// <summary>
    /// Keep the hit targets independent of the artwork. A 34 DIP disk encloses the face
    /// including its shoulders and leaves a small optical inset.
    /// </summary>
    public const double CircleDiameter = 34;

    /// <summary>
    /// Clear space both between adjacent circles and from each end circle to the outer edge.
    /// </summary>
    public const double CapsuleGap = 4;

    /// <summary>
    /// Inset the circles by one border plus padding. Both forms use the same face center.
    /// </summary>
    public static readonly Thickness CapsulePadding = new(CapsuleGap - 1);

    /// <summary>
    /// Padding inside the ask card's one-pixel border.
    /// </summary>
    public static readonly Thickness CardPadding = new(CapsuleGap - 1 + (CircleDiameter - AvatarSize) / 2);

    /// <summary>
    /// Three circular targets with equal internal and external gaps.
    /// </summary>
    public static readonly Size CapsuleSize = new(3 * CircleDiameter + 4 * CapsuleGap, CircleDiameter + 2 * CapsuleGap);

    /// <summary>
    /// Selection mode reserves space for the localized Done button and item count.
    /// </summary>
    public static readonly Size PickerSize = new(196d, CapsuleSize.Height);

    /// <summary>
    /// The working-area width below which forms span most of the screen width.
    /// </summary>
    private const double CompactWidth = 840d;

    // Reduce the inset before shrinking below the host chat's minimum size.
    private static readonly Size ChatMinimum = new(400d, 300d);

    private static double Inset(double length, double minimum) => Math.Clamp((length - minimum) / 2, 0, EdgeMargin);

    /// <summary>
    /// Returns whether a placement docks at the top edge.
    /// </summary>
    public static bool IsTop(AssistantPlacement placement) =>
        placement is AssistantPlacement.TopLeft or AssistantPlacement.TopCenter or AssistantPlacement.TopRight;

    /// <summary>
    /// Docks a form of the requested size at one slot, shrinking it to fit the area.
    /// </summary>
    public static Rect Dock(Rect area, Size size, AssistantPlacement placement)
    {
        var horizontal = Inset(area.Width, ChatMinimum.Width);
        var vertical = Inset(area.Height, ChatMinimum.Height);
        var width = Math.Clamp(size.Width, 0, Math.Max(0, area.Width - 2 * horizontal));
        var height = Math.Clamp(size.Height, 0, Math.Max(0, area.Height - 2 * vertical));
        var x = placement switch
        {
            AssistantPlacement.TopLeft or AssistantPlacement.BottomLeft => area.Left + horizontal,
            AssistantPlacement.TopCenter or AssistantPlacement.BottomCenter => area.Center.X - width / 2,
            _ => area.Right - horizontal - width
        };
        var y = IsTop(placement) ? area.Top + vertical : area.Bottom - vertical - height;
        return new Rect(x, y, width, height);
    }

    /// <summary>
    /// Compares actual dock positions. A full-width or full-height panel has coincident slots on one
    /// axis. Preserve that axis when the user drags along the other one.
    /// </summary>
    public static AssistantPlacement GetNearestPlacement(Rect area, Rect bounds, AssistantPlacement previous)
    {
        var first = Dock(area, bounds.Size, AssistantPlacement.TopLeft);
        var last = Dock(area, bounds.Size, AssistantPlacement.BottomRight);
        var offset = bounds.Center - area.Center;
        var travel = last.Position - first.Position;
        var isTop = travel.Y < 2 && Math.Abs(offset.Y) < LassoCanvas.DragThreshold ? IsTop(previous) : offset.Y < 0;
        var threshold = Math.Max(travel.X / 4, 0.5);
        if (travel.X < 2 && Math.Abs(offset.X) < LassoCanvas.DragThreshold)
        {
            return previous switch
            {
                AssistantPlacement.TopLeft or AssistantPlacement.BottomLeft => isTop ? AssistantPlacement.TopLeft : AssistantPlacement.BottomLeft,
                AssistantPlacement.TopRight or AssistantPlacement.BottomRight => isTop ? AssistantPlacement.TopRight : AssistantPlacement.BottomRight,
                _ => isTop ? AssistantPlacement.TopCenter : AssistantPlacement.BottomCenter
            };
        }

        if (offset.X < -threshold) return isTop ? AssistantPlacement.TopLeft : AssistantPlacement.BottomLeft;
        if (offset.X > threshold) return isTop ? AssistantPlacement.TopRight : AssistantPlacement.BottomRight;
        return isTop ? AssistantPlacement.TopCenter : AssistantPlacement.BottomCenter;
    }

    /// <summary>
    /// Blend the compact and desktop widths across the breakpoint to avoid a 120 DIP jump on resize.
    /// </summary>
    public static double GetPanelWidth(Rect area)
    {
        var available = Math.Max(0, area.Width - 2 * Inset(area.Width, ChatMinimum.Width));
        return Math.Min(available, 440 + Math.Clamp(CompactWidth - area.Width, 0, 120));
    }

    /// <summary>
    /// Returns the answer window's size before docking clips it to the available height.
    /// </summary>
    public static Size GetAnswerSize(Rect area) => new(GetPanelWidth(area), Math.Clamp(area.Height * 0.5, 320d, 600d));

    /// <summary>
    /// Expand each axis independently. A short work area should not force an ultrawide chat.
    /// </summary>
    public static Rect GetExpandedBounds(Rect area, AssistantPlacement placement)
    {
        var size = new Size(Math.Clamp(area.Width * 0.6, CompactWidth - 2 * EdgeMargin, 900), Math.Clamp(area.Height * 0.8, 680, 1000));
        return Dock(area, size, placement);
    }

    /// <summary>
    /// Removes an on-screen keyboard from a working area. Only a keyboard along the bottom edge is subtracted; other
    /// occlusions leave the area unchanged because docked forms cannot avoid them reliably.
    /// </summary>
    /// <param name="area">The working area.</param>
    /// <param name="occluded">The keyboard's bounds in the same coordinates, or an empty rectangle.</param>
    public static Rect ExcludeKeyboard(Rect area, Rect occluded)
    {
        // IME rectangles may belong to the adjacent monitor, float above the dock or be rounded
        // one pixel short when converted between screen and client coordinates.
        if (occluded.Width <= 0 || occluded.Height <= 0 || occluded.Right <= area.Left || occluded.Left >= area.Right ||
            occluded.Top <= area.Top || occluded.Top >= area.Bottom || occluded.Bottom < area.Bottom - 1) return area;

        return new Rect(area.X, area.Y, area.Width, occluded.Top - area.Y);
    }

    /// <summary>
    /// Converts a rectangle in desktop pixels to device-independent pixels relative to a screen's origin.
    /// </summary>
    public static Rect ToLocal(PixelRect bounds, PixelRect screen, double scale) => new(
        (bounds.X - screen.X) / scale,
        (bounds.Y - screen.Y) / scale,
        bounds.Width / scale,
        bounds.Height / scale);

    /// <summary>
    /// Converts a rectangle in device-independent pixels relative to a screen back to desktop pixels.
    /// </summary>
    public static PixelRect ToDesktop(Rect bounds, PixelRect screen, double scale)
    {
        // Round the edges independently so two forms sharing a right/bottom edge share the same pixel.
        var left = (int)Math.Round(bounds.Left * scale);
        var top = (int)Math.Round(bounds.Top * scale);
        var right = (int)Math.Round(bounds.Right * scale);
        var bottom = (int)Math.Round(bounds.Bottom * scale);
        return new PixelRect(screen.X + left, screen.Y + top, Math.Max(1, right - left), Math.Max(1, bottom - top));
    }
}
