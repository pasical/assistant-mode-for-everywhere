using Everywhere.I18N;
using Everywhere.Mods.AssistantMode.I18N;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Names the six places on a screen's working area where assistant windows dock: the four corners and the centers
/// of the top and bottom edges. Every assistant form docks at one of them, keeping the center of the screen clear.
/// </summary>
public enum AssistantPlacement
{
    /// <summary>
    /// The bottom-right corner (default).
    /// </summary>
    [DynamicLocaleKey(LocaleKey.Assistant_Placement_BottomRight)]
    BottomRight,

    /// <summary>
    /// Centered along the bottom edge.
    /// </summary>
    [DynamicLocaleKey(LocaleKey.Assistant_Placement_BottomCenter)]
    BottomCenter,

    /// <summary>
    /// The bottom-left corner.
    /// </summary>
    [DynamicLocaleKey(LocaleKey.Assistant_Placement_BottomLeft)]
    BottomLeft,

    /// <summary>
    /// The top-left corner.
    /// </summary>
    [DynamicLocaleKey(LocaleKey.Assistant_Placement_TopLeft)]
    TopLeft,

    /// <summary>
    /// Centered along the top edge.
    /// </summary>
    [DynamicLocaleKey(LocaleKey.Assistant_Placement_TopCenter)]
    TopCenter,

    /// <summary>
    /// The top-right corner.
    /// </summary>
    [DynamicLocaleKey(LocaleKey.Assistant_Placement_TopRight)]
    TopRight
}
