using Avalonia;
using Everywhere.Automation;
using Everywhere.Interop;
using Everywhere.Mods.AssistantMode.HostIntegration;
using Everywhere.ProcessIsolation.Automation;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Describes one salient on-screen target found by <see cref="SubjectScanner"/>.
/// </summary>
/// <param name="Bounds">The target bounds in platform desktop coordinates.</param>
/// <param name="ProbePoint">A desktop point at which the Host picker resolved this target.</param>
/// <param name="Mode">The picker mode that resolved this target.</param>
/// <param name="Type">The resolved element type.</param>
public readonly record struct SubjectCandidate(
    PixelRect Bounds,
    PixelPoint ProbePoint,
    ScreenSelectionMode Mode,
    VisualElementType Type)
{
    internal int? ProcessId { get; init; }
    internal PixelRect? FrameBounds { get; init; }
    internal IReadOnlyList<PixelRect>? Occluders { get; init; }
}

/// <summary>
/// Finds at most <see cref="MaximumCount"/> salient subjects on one screen: visible application windows, or, when
/// one window fills the screen, the large content elements inside it, such as images and tables. It also resolves
/// the element a circled region means.
/// </summary>
/// <remarks>
/// The Main process cannot enumerate an accessibility tree structurally; the Automation Host only exposes
/// model-facing text queries and the interactive picker. The picker is used here as a hit-test probe over a
/// coarse grid. It already excludes Everywhere's own surfaces, so probing works while the overlay covers the
/// screen. A candidate is described by the point and mode that resolved it, so the same element can later be
/// confirmed through a fresh picker without retaining remote anchors for targets the user never selects.
/// </remarks>
public sealed class SubjectScanner(IHostedVisualContext visualContext)
{
    /// <summary>
    /// The maximum number of subjects marked at once.
    /// </summary>
    public const int MaximumCount = 6;

    /// <summary>
    /// Element types marked inside a full-screen window, in order of preference.
    /// </summary>
    private static readonly VisualElementType[] ContentTypes =
        [VisualElementType.Image, VisualElementType.Table, VisualElementType.DataGrid, VisualElementType.Document];

    /// <summary>
    /// Picker modes probed for a circled region, from the most specific.
    /// </summary>
    private static readonly ScreenSelectionMode[] RegionModes = [ScreenSelectionMode.Element, ScreenSelectionMode.Window];

    // A window covering this much of the screen is treated as full-screen content whose images are the
    // interesting targets; smaller windows are themselves the targets.
    private const double DominantWindowCoverage = 0.85;
    private const double MinimumWindowCoverage = 0.02;
    private const double MinimumImageCoverage = 0.03;
    private const double MaximumImageCoverageOfWindow = 0.9;
    private const int WindowProbeColumns = 4;
    private const int WindowProbeRows = 4;
    private const int ElementProbeColumns = 6;
    private const int ElementProbeRows = 6;

    /// <summary>
    /// Scans one screen. Returns an empty list when the platform resolves nothing.
    /// </summary>
    /// <param name="screenBounds">The scanned screen in platform desktop coordinates.</param>
    /// <param name="focusedBounds">Bounds observed before opening the overlay, used to probe small focused windows.</param>
    /// <param name="windowFallback">Publishes the window while the accessibility host scans it for images.</param>
    /// <param name="cancellationToken">Stops probing; already resolved targets are discarded.</param>
    public async Task<IReadOnlyList<SubjectCandidate>> ScanAsync(
        PixelRect screenBounds, PixelRect? focusedBounds, IProgress<SubjectCandidate> windowFallback, CancellationToken cancellationToken)
    {
        using var picker = await visualContext.BeginPickerAsync(cancellationToken).ConfigureAwait(false);
        var screenArea = Area(screenBounds);
        SubjectCandidate? focused = null;
        if (focusedBounds is { } prior)
        {
            var visible = prior.Intersect(screenBounds);
            if (Area(visible) > 0)
            {
                var point = new PixelPoint(visible.X + visible.Width / 2, visible.Y + visible.Height / 2);
                var result = await visualContext.UpdatePickerAsync(picker, point, ScreenSelectionMode.Window, cancellationToken)
                    .ConfigureAwait(false);
                if (result.Snapshot is { Bounds: { } bounds } snapshot && Area(bounds.Intersect(screenBounds)) > 0)
                    focused = new SubjectCandidate(bounds, point, ScreenSelectionMode.Window, snapshot.Type ?? VisualElementType.Unknown) { ProcessId = snapshot.ProcessId };
            }
        }
        var windows = await ProbeAsync(
                picker,
                screenBounds,
                WindowProbeColumns,
                WindowProbeRows,
                ScreenSelectionMode.Window,
                bounds => Area(bounds.Intersect(screenBounds)) >= screenArea * MinimumWindowCoverage,
                cancellationToken)
            .ConfigureAwait(false);
        if (focused is { } focusedWindow && windows.All(candidate => candidate.Bounds != focusedWindow.Bounds))
            windows.Add(focusedWindow);
        if (windows.Count == 0) return [];

        var stack = MacWindowStack.Capture(screenBounds);
        if (stack.Count > 0)
        {
            for (var index = 0; index < windows.Count; index++)
                windows[index] = MacWindowStack.Locate(windows[index], stack);
            windows.RemoveAll(static window => window.FrameBounds is { Width: 0 });
            if (windows.Count == 0) return [];
        }

        var dominant = windows.MaxBy(window => Area(window.Bounds.Intersect(screenBounds)));
        // Keep the foreground windows available even if a maximized background app
        // would normally trigger the content-only pass.
        if ((dominant.Occluders is { Count: > 0 } && windows.Count > 1) ||
            Area(dominant.Bounds.Intersect(screenBounds)) < screenArea * DominantWindowCoverage)
        {
            return windows
                .OrderByDescending(window => Area(window.Bounds.Intersect(screenBounds)))
                .Take(MaximumCount)
                .ToList();
        }

        windowFallback.Report(dominant);
        var region = dominant.Bounds.Intersect(screenBounds);
        var regionArea = Area(region);
        var images = await ProbeAsync(
                picker,
                region,
                ElementProbeColumns,
                ElementProbeRows,
                ScreenSelectionMode.Element,
                bounds => Area(bounds) >= screenArea * MinimumImageCoverage && Area(bounds) <= regionArea * MaximumImageCoverageOfWindow,
                cancellationToken,
                ContentTypes)
            .ConfigureAwait(false);
        if (images.Count == 0) return [dominant];

        var matched = images
            .Select(image => MacWindowStack.Locate(image, stack))
            .Where(image => image.FrameBounds is not { Width: 0 })
            .OrderBy(image => Array.IndexOf(ContentTypes, image.Type))
            .ThenByDescending(image => Area(image.Bounds))
            .Take(MaximumCount)
            .ToList();
        return matched.Count == 0 ? [dominant] : matched;
    }

    /// <summary>
    /// Resolves the element a circled region most likely means: the element, or failing that the window, under the
    /// region's center whose bounds overlap the region by at least <paramref name="minimumOverlap"/> as intersection
    /// over union. Returns <see langword="null"/> when nothing matches closely enough.
    /// </summary>
    /// <param name="region">The circled region's bounds in platform desktop coordinates.</param>
    /// <param name="center">The point probed, usually the circled outline's centroid.</param>
    /// <param name="minimumOverlap">The minimum intersection over union, from 0 to 1.</param>
    /// <param name="cancellationToken">Cancels probing.</param>
    public async Task<RemoteVisualAnchor?> ResolveRegionAsync(
        PixelRect region,
        PixelPoint center,
        double minimumOverlap,
        CancellationToken cancellationToken)
    {
        var picker = await visualContext.BeginPickerAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var mode in RegionModes)
            {
                var observation = await visualContext.UpdatePickerAsync(picker, center, mode, cancellationToken).ConfigureAwait(false);
                if (observation.Snapshot is not { Bounds: { } bounds } || GetOverlap(bounds, region) < minimumOverlap) continue;

                // The picker confirms its latest observation, which is the matching one.
                return await visualContext.ConfirmPickerAsync(picker, observation, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return null;
        }
        finally
        {
            picker.Dispose();
        }
    }

    /// <summary>
    /// Returns the intersection over union of two rectangles, from 0 for disjoint to 1 for identical rectangles.
    /// </summary>
    public static double GetOverlap(PixelRect first, PixelRect second)
    {
        var intersection = Area(first.Intersect(second));
        var union = Area(first) + Area(second) - intersection;
        return union <= 0 ? 0d : (double)intersection / union;
    }

    /// <summary>
    /// Confirms a scanned candidate into a remote anchor through a fresh picker.
    /// Returns <see langword="null" /> when the point now resolves to a different target.
    /// </summary>
    public async Task<RemoteVisualAnchor?> AcquireAsync(SubjectCandidate candidate, CancellationToken cancellationToken)
    {
        var picker = await visualContext.BeginPickerAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var observation = await visualContext.UpdatePickerAsync(picker, candidate.ProbePoint, candidate.Mode, cancellationToken)
                .ConfigureAwait(false);
            if (observation.Snapshot is not { Bounds: { } bounds } || bounds != candidate.Bounds ||
                candidate.ProcessId is { } pid && observation.Snapshot.Value.ProcessId != pid) return null;

            // Confirmation consumes the picker on the Host; disposing it afterwards only releases the local handle.
            return await visualContext.ConfirmPickerAsync(picker, observation, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            picker.Dispose();
        }
    }

    private async Task<List<SubjectCandidate>> ProbeAsync(
        RemoteVisualPicker picker,
        PixelRect region,
        int columns,
        int rows,
        ScreenSelectionMode mode,
        Func<PixelRect, bool> isAccepted,
        CancellationToken cancellationToken,
        VisualElementType[]? acceptedTypes = null)
    {
        var candidates = new List<SubjectCandidate>();
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                var point = new PixelPoint(
                    region.X + (int)(region.Width * (column + 0.5) / columns),
                    region.Y + (int)(region.Height * (row + 0.5) / rows));
                var observation = await visualContext.UpdatePickerAsync(picker, point, mode, cancellationToken).ConfigureAwait(false);
                if (observation.Snapshot is not { Bounds: { } bounds } snapshot) continue;
                if (acceptedTypes is not null && (snapshot.Type is not { } type || !acceptedTypes.Contains(type))) continue;
                if (!isAccepted(bounds) || candidates.Any(candidate => candidate.Bounds == bounds)) continue;

                candidates.Add(new SubjectCandidate(bounds, point, mode, snapshot.Type ?? VisualElementType.Unknown) { ProcessId = snapshot.ProcessId });
            }
        }

        return candidates;
    }

    private static long Area(PixelRect bounds) => (long)Math.Max(0, bounds.Width) * Math.Max(0, bounds.Height);
}
