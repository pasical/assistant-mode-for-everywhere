using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Everywhere.Views;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Reports whether an assistant window currently has an active text-input composition, combining the focused
/// <see cref="ChatTextEditor"/>'s preedit/composition state with AppKit's native <c>hasMarkedText</c> on macOS.
/// </summary>
/// <remarks>
/// Host integration #8 (see HostIntegration.md). Matches the host's <c>MacWindowInputCapture.IsComposing</c>
/// check on macOS so Escape, Enter submission and focus-loss collapse leave active IME compositions untouched.
/// </remarks>
public static class ImeComposition
{
    private const string ObjCRuntime = "/usr/lib/libobjc.A.dylib";

    private static readonly PropertyInfo? EditorIsComposingProperty =
        typeof(ChatTextEditor).GetProperty("IsComposing", BindingFlags.Instance | BindingFlags.Public);

    private static readonly IntPtr RespondsToSelectorSel =
        OperatingSystem.IsMacOS() ? TryRegisterSelector("respondsToSelector:") : IntPtr.Zero;

    private static readonly IntPtr HasMarkedTextSel =
        OperatingSystem.IsMacOS() ? TryRegisterSelector("hasMarkedText") : IntPtr.Zero;

    /// <summary>
    /// Returns <see langword="true"/> when an IME preedit or inline composition session is active in <paramref name="window"/>.
    /// </summary>
    public static bool IsComposing(Window window)
    {
        if (window.FocusManager?.GetFocusedElement() is Visual focused &&
            focused.FindAncestorOfType<ChatTextEditor>(includeSelf: true) is { } editor)
        {
            if (editor.PreeditText is { Length: > 0 }) return true;
            if (EditorIsComposingProperty?.GetValue(editor) is true) return true;
        }

        if (!OperatingSystem.IsMacOS() ||
            RespondsToSelectorSel == IntPtr.Zero ||
            HasMarkedTextSel == IntPtr.Zero ||
            window.TryGetPlatformHandle() is not IMacOSTopLevelPlatformHandle { NSView: var nsView } ||
            nsView == IntPtr.Zero)
        {
            return false;
        }

        return SendBool(nsView, RespondsToSelectorSel, HasMarkedTextSel) &&
            SendBool(nsView, HasMarkedTextSel);
    }

    private static IntPtr TryRegisterSelector(string name)
    {
        try
        {
            return RegisterSelector(name);
        }
        catch (DllNotFoundException)
        {
            return IntPtr.Zero;
        }
        catch (EntryPointNotFoundException)
        {
            return IntPtr.Zero;
        }
    }

    [DllImport(ObjCRuntime, EntryPoint = "sel_registerName", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr RegisterSelector(string name);

    [DllImport(ObjCRuntime, EntryPoint = "objc_msgSend", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SendBool(IntPtr receiver, IntPtr selector);

    [DllImport(ObjCRuntime, EntryPoint = "objc_msgSend", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SendBool(IntPtr receiver, IntPtr selector, IntPtr arg);
}
