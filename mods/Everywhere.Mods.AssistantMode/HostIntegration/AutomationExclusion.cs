using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Hides interactive assistant windows from Windows UI Automation, so element probes under them reach the
/// application below rather than the assistant itself.
/// </summary>
/// <remarks>
/// Host integration #6 (see HostIntegration.md). The host marks its passive overlays with the
/// <c>UIA_WindowVisibilityOverridden</c> window property, but removes it from every hit-testable window. Assistant
/// windows are hit-testable yet must stay invisible to the element probes that scan and resolve subjects, as the host's
/// own picker windows are. Other platforms need nothing here.
/// </remarks>
public static class AutomationExclusion
{
    private const string VisibilityOverriddenProperty = "UIA_WindowVisibilityOverridden";

    /// <summary>
    /// The value the host stores in the property for windows it hides from UI Automation.
    /// </summary>
    private static readonly IntPtr HiddenValue = 2;

    /// <summary>
    /// Excludes a window from UI Automation. Call after the window's input policy has been applied, which may
    /// otherwise remove the exclusion again.
    /// </summary>
    public static void Apply(Window window)
    {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle() is not { Handle: var handle } || handle == IntPtr.Zero) return;

        SetProp(handle, VisibilityOverriddenProperty, HiddenValue);
    }

    [DllImport("user32.dll", EntryPoint = "SetPropW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProp(IntPtr window, string name, IntPtr value);
}
