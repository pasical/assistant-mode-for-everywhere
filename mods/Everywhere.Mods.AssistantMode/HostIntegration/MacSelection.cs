using System.Runtime.InteropServices;
using Everywhere.ProcessIsolation.Automation;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Reads only AXSelectedText from the foreground application. The system pasteboard, keyboard
/// simulation and permission prompts are deliberately absent. Fail closed on missing AX access.
/// </summary>
internal static class MacSelection
{
    private const string AX = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    /// <summary>
    /// Snapshot the source identity on the main thread before opening any assistant windows.
    /// </summary>
    public static (int Pid, string? Bundle) Foreground()
    {
        var workspace = Send(objc_getClass("NSWorkspace"), sel_registerName("sharedWorkspace"));
        var app = Send(workspace, sel_registerName("frontmostApplication"));
        return ((int)Send(app, sel_registerName("processIdentifier")), ReadString(Send(app, sel_registerName("bundleIdentifier")), 512));
    }

    /// <summary>
    /// Blocking accessibility messages run on a worker with a short per-element timeout.
    /// </summary>
    public static TextSelectionText Read(int pid, bool excludeFullscreen)
    {
        if (!AXIsProcessTrusted()) return default;
        using var app = new Reference(AXUIElementCreateApplication(pid));
        if (app.Value == 0) return default;
        AXUIElementSetMessagingTimeout(app.Value, 0.08f);
        if (excludeFullscreen)
        {
            using var window = Copy(app.Value, "AXFocusedWindow");
            using var fullscreen = Copy(window.Value, "AXFullScreen");
            if (fullscreen.Value != 0 && CFGetTypeID(fullscreen.Value) == CFBooleanGetTypeID() && CFBooleanGetValue(fullscreen.Value)) return default;
        }

        using var element = Copy(app.Value, "AXFocusedUIElement");
        if (element.Value == 0 || AXUIElementGetPid(element.Value, out var owner) != 0 || owner != pid) return default;
        AXUIElementSetMessagingTimeout(element.Value, 0.08f);
        using var subrole = Copy(element.Value, "AXSubrole");
        if (ReadString(subrole.Value, 128) == "AXSecureTextField") return default;
        using var selected = Copy(element.Value, "AXSelectedText");
        const int limit = TextSelectionTextBudget.MaximumNativeReadCharacters;
        var text = ReadString(selected.Value, limit);
        if (string.IsNullOrWhiteSpace(text)) return default;
        var isTruncated = CFStringGetLength(selected.Value) > limit;
        if (isTruncated && char.IsHighSurrogate(text[^1])) text = text[..^1];
        return TextSelectionTextBudget.Apply(text, isTruncated);
    }

    private static Reference Copy(nint element, string name)
    {
        if (element == 0) return default;
        using var key = new Reference(CFStringCreateWithCString(0, name, 0x08000100));
        return AXUIElementCopyAttributeValue(element, key.Value, out var result) == 0 ? new Reference(result) : default;
    }

    private static string? ReadString(nint value, int maxLength)
    {
        if (value == 0 || CFGetTypeID(value) != CFStringGetTypeID()) return null;
        var count = (int)Math.Min(CFStringGetLength(value), maxLength);
        if (count <= 0) return null;
        var buffer = new char[count];
        CFStringGetCharacters(value, new Range(0, count), buffer);
        return new string(buffer);
    }

    private readonly record struct Reference(nint Value) : IDisposable
    {
        public void Dispose()
        {
            if (Value != 0) CFRelease(Value);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Range(nint Start, nint Length);

    [DllImport(ObjC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector);
    [DllImport(AX)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXIsProcessTrusted();
    [DllImport(AX)] private static extern nint AXUIElementCreateApplication(int pid);
    [DllImport(AX)] private static extern int AXUIElementSetMessagingTimeout(nint element, float seconds);
    [DllImport(AX)] private static extern int AXUIElementGetPid(nint element, out int pid);
    [DllImport(AX)] private static extern int AXUIElementCopyAttributeValue(nint element, nint name, out nint value);
    [DllImport(CF)] private static extern nint CFStringCreateWithCString(nint allocator, string text, uint encoding);
    [DllImport(CF)] private static extern nint CFGetTypeID(nint value);
    [DllImport(CF)] private static extern nint CFStringGetTypeID();
    [DllImport(CF)] private static extern nint CFBooleanGetTypeID();
    [DllImport(CF)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CFBooleanGetValue(nint value);
    [DllImport(CF)] private static extern nint CFStringGetLength(nint text);
    [DllImport(CF, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void CFStringGetCharacters(nint text, Range range, [Out] char[] characters);
    [DllImport(CF)] private static extern void CFRelease(nint value);
}
