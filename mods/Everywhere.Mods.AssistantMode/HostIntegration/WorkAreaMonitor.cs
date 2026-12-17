using System.Text.Json;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Threading;
using Everywhere.Extensions;
using Microsoft.Extensions.Logging;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Reports each screen's working area: the part not covered by panels, docks and on-screen keyboards that reserve
/// space, which is where assistant forms dock.
/// </summary>
/// <remarks>
/// <para>
/// Host integration #5 (see HostIntegration.md). Windows and macOS report working areas through Avalonia screens.
/// On Hyprland the host's screens report whole outputs, so the monitor reads each output's reserved zones over IPC
/// and follows layer-surface and monitor events to update them without polling. On-screen keyboards that do not
/// reserve space cannot be observed this way.
/// </para>
/// <para>
/// <see cref="GetWorkingArea"/> and <see cref="Changed"/> belong to the UI thread; IPC runs in the background.
/// </para>
/// </remarks>
public sealed class WorkAreaMonitor : IDisposable
{
    /// <summary>
    /// Occurs on the UI thread when a working area may have changed.
    /// </summary>
    public event EventHandler? Changed;

    private const double PositionTolerance = 2d;
    private static readonly string[] RefreshEvents =
        ["openlayer", "closelayer", "monitoradded", "monitoraddedv2", "monitorremoved", "monitorremovedv2", "configreloaded"];

    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private IReadOnlyList<HyprlandOutput> _outputs = [];
    private int _refreshGeneration;

    /// <summary>
    /// Starts observing reserved zones when the host runs in Hyprland.
    /// </summary>
    /// <param name="ipc">The Hyprland connection, or <see langword="null"/> on other desktops.</param>
    /// <param name="logger">Receives IPC failures, which leave the Avalonia working areas in effect.</param>
    public WorkAreaMonitor(HyprlandIpc? ipc, ILogger logger)
    {
        _logger = logger;
        if (ipc is null) return;

        RefreshAsync(ipc).Detach(_logger.ToExceptionHandler());
        ListenAsync(ipc).Detach(_logger.ToExceptionHandler());
    }

    /// <summary>
    /// Returns a screen's working area in platform desktop coordinates.
    /// </summary>
    public PixelRect GetWorkingArea(Screen screen)
    {
        var area = screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0 ? screen.WorkingArea : screen.Bounds;
        if (FindOutput(screen.Bounds) is not { } output) return area;

        var factor = screen.Bounds.Width / output.LogicalWidth;
        var left = (int)Math.Round(output.ReservedLeft * factor);
        var top = (int)Math.Round(output.ReservedTop * factor);
        var right = (int)Math.Round(output.ReservedRight * factor);
        var bottom = (int)Math.Round(output.ReservedBottom * factor);
        var reserved = new PixelRect(
            screen.Bounds.X + left,
            screen.Bounds.Y + top,
            Math.Max(1, screen.Bounds.Width - left - right),
            Math.Max(1, screen.Bounds.Height - top - bottom));
        var intersection = area.Intersect(reserved);
        return intersection.Width > 0 && intersection.Height > 0 ? intersection : area;
    }

    /// <summary>
    /// Converts bounds on a screen from platform desktop coordinates to Hyprland's logical layout coordinates.
    /// </summary>
    /// <returns>The layout bounds, or <see langword="null"/> outside Hyprland or before the screen's output is known.</returns>
    public Rect? ToLayout(Screen screen, PixelRect bounds)
    {
        if (FindOutput(screen.Bounds) is not { } output) return null;

        var factor = output.LogicalWidth / screen.Bounds.Width;
        return new Rect(
            output.X + (bounds.X - screen.Bounds.X) * factor,
            output.Y + (bounds.Y - screen.Bounds.Y) * factor,
            bounds.Width * factor,
            bounds.Height * factor);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    /// <summary>
    /// Pairs an Avalonia screen with a Hyprland output. Outputs are laid out in logical pixels; a screen matches the
    /// output whose logical rectangle, scaled to the screen's width, starts where the screen starts.
    /// </summary>
    private HyprlandOutput? FindOutput(PixelRect screen)
    {
        var outputs = _outputs;
        if (outputs.Count == 1) return outputs[0];

        foreach (var output in outputs)
        {
            var factor = screen.Width / output.LogicalWidth;
            if (Math.Abs(output.X * factor - screen.X) <= PositionTolerance &&
                Math.Abs(output.Y * factor - screen.Y) <= PositionTolerance &&
                Math.Abs(output.LogicalHeight * factor - screen.Height) <= PositionTolerance)
            {
                return output;
            }
        }

        return null;
    }

    private async Task ListenAsync(HyprlandIpc ipc)
    {
        try
        {
            await ipc.ListenAsync(
                    line =>
                    {
                        var separator = line.IndexOf(">>", StringComparison.Ordinal);
                        var name = separator < 0 ? line : line[..separator];
                        if (RefreshEvents.Contains(name)) RefreshAsync(ipc).Detach(_logger.ToExceptionHandler());
                    },
                    _lifetime.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or System.Net.Sockets.SocketException)
        {
            _logger.LogDebug(exception, "Assistant mode stopped following Hyprland events.");
        }
    }

    private async Task RefreshAsync(HyprlandIpc ipc)
    {
        var generation = Interlocked.Increment(ref _refreshGeneration);
        IReadOnlyList<HyprlandOutput> outputs;
        try
        {
            using var document = await ipc.ReadAsync("monitors", _lifetime.Token).ConfigureAwait(false);
            outputs = document.RootElement.EnumerateArray().Select(HyprlandOutput.Parse).OfType<HyprlandOutput>().ToList();
        }
        catch (Exception exception) when (exception is IOException or System.Net.Sockets.SocketException or JsonException or
                                              InvalidOperationException or KeyNotFoundException)
        {
            _logger.LogDebug(exception, "Assistant mode could not read Hyprland reserved zones.");
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (generation != Volatile.Read(ref _refreshGeneration) || _lifetime.IsCancellationRequested) return;

            _outputs = outputs;
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>
    /// One Hyprland output in logical layout pixels, with the space reserved along each edge.
    /// </summary>
    private sealed record HyprlandOutput(
        double X,
        double Y,
        double LogicalWidth,
        double LogicalHeight,
        double ReservedLeft,
        double ReservedTop,
        double ReservedRight,
        double ReservedBottom)
    {
        public static HyprlandOutput? Parse(JsonElement monitor)
        {
            var scale = monitor.GetProperty("scale").GetDouble();
            if (scale <= 0) return null;

            // Odd transforms rotate the output by 90 degrees, which swaps its logical width and height.
            var isRotated = monitor.TryGetProperty("transform", out var transform) && transform.GetInt32() % 2 == 1;
            var width = monitor.GetProperty("width").GetDouble() / scale;
            var height = monitor.GetProperty("height").GetDouble() / scale;
            if (isRotated) (width, height) = (height, width);
            if (width <= 0 || height <= 0) return null;

            // Hyprland lists reserved space as left, top, right, bottom.
            var reserved = monitor.GetProperty("reserved").EnumerateArray().Select(static value => value.GetDouble()).ToArray();
            if (reserved.Length != 4) return null;

            return new HyprlandOutput(
                monitor.GetProperty("x").GetDouble(),
                monitor.GetProperty("y").GetDouble(),
                width,
                height,
                reserved[0],
                reserved[1],
                reserved[2],
                reserved[3]);
        }
    }
}
