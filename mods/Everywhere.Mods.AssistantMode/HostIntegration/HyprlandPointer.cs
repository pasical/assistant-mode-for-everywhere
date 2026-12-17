using System.Globalization;
using Avalonia;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Moves the Hyprland pointer onto a window the assistant is about to present, so the compositor leaves focus there.
/// </summary>
/// <remarks>
/// <para>
/// Host integration #7 (see HostIntegration.md). When a surface maps or unmaps, Hyprland can hand focus to the window
/// under the pointer. Touch input does not move the pointer, so after a tap it still rests wherever it was last
/// moved, and the window there takes focus from the window just presented. When that is another Everywhere window,
/// the host chat window also hides itself as if the user had left it.
/// </para>
/// <para>
/// A pointer already inside the bounds is left alone, which is the usual case with a mouse, since the user clicked the
/// capsule or dragged the window there. So is a pointer the user configured Hyprland never to warp.
/// </para>
/// </remarks>
public static class HyprlandPointer
{
    /// <summary>
    /// Moves the pointer to the center of the bounds unless it is already inside them.
    /// </summary>
    /// <param name="ipc">The Hyprland connection.</param>
    /// <param name="bounds">The window's bounds in Hyprland's logical layout coordinates.</param>
    /// <param name="cancellationToken">Stops waiting for the compositor.</param>
    public static async Task MoveIntoAsync(HyprlandIpc ipc, Rect bounds, CancellationToken cancellationToken)
    {
        using (var position = await ipc.ReadAsync("cursorpos", cancellationToken).ConfigureAwait(false))
        {
            var pointer = new Point(position.RootElement.GetProperty("x").GetDouble(), position.RootElement.GetProperty("y").GetDouble());
            if (bounds.Contains(pointer)) return;
        }

        using (var option = await ipc.ReadAsync("getoption cursor:no_warps", cancellationToken).ConfigureAwait(false))
        {
            if (option.RootElement.TryGetProperty("int", out var isNoWarps) && isNoWarps.GetInt32() != 0) return;
        }

        var center = bounds.Center;
        await ipc.ExecuteLuaAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"hl.dispatch(hl.dsp.cursor.move({{x={Math.Round(center.X)},y={Math.Round(center.Y)}}}))"),
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Returns whether Hyprland's active window currently belongs to another process.
    /// </summary>
    /// <remarks>
    /// On touch input, the stale pointer inside a topmost floating assistant window can cause the host's 60 ms
    /// topmost re-raise pass (<c>alter_zorder</c>) to steal focus back from the application the user just tapped.
    /// Checking <c>j/activewindow</c> lets unpinned windows collapse immediately when an external process took focus,
    /// before that re-raise runs, while still debouncing intra-process focus changes such as popups and dialogs.
    /// </remarks>
    public static async Task<bool> IsExternalWindowActiveAsync(HyprlandIpc ipc, CancellationToken cancellationToken)
    {
        try
        {
            using var active = await ipc.ReadAsync("activewindow", cancellationToken).ConfigureAwait(false);
            if (active.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            if (!active.RootElement.TryGetProperty("pid", out var pidElement) || pidElement.ValueKind != System.Text.Json.JsonValueKind.Number)
            {
                return false;
            }

            var pid = pidElement.GetInt32();
            return pid > 0 && pid != Environment.ProcessId;
        }
        catch
        {
            return false;
        }
    }
}
