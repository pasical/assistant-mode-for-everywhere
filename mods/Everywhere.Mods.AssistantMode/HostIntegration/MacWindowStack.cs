using System.Runtime.InteropServices;
using Avalonia;
using Everywhere.Interop;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Matches the picker's desktop coordinates to front-to-back Quartz frames. Keep only geometry
/// and process IDs for one scan. Neither titles nor screen images are needed for occlusion.
/// </summary>
internal static class MacWindowStack
{
    private const string Quartz = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint OnScreenExcludingDesktop = 1 | 16;
    private const int InputOverlayLevel = 20;

    internal readonly record struct Frame(int ProcessId, PixelRect Bounds);

    public static IReadOnlyList<Frame> Capture(PixelRect screen)
    {
        if (!OperatingSystem.IsMacOS()) return [];

        try
        {
            using var windows = new Reference(CGWindowListCopyWindowInfo(OnScreenExcludingDesktop, 0));
            if (windows.Handle == 0) return [];
            var count = CFArrayGetCount(windows.Handle);
            if (count is <= 0 or > 4096) return [];

            using var owner = Key("kCGWindowOwnerPID");
            using var bounds = Key("kCGWindowBounds");
            using var alpha = Key("kCGWindowAlpha");
            using var layer = Key("kCGWindowLayer");
            var result = new List<Frame>();
            for (var index = 0; index < count; index++)
            {
                var entry = CFArrayGetValueAtIndex(windows.Handle, index);
                if (entry == 0) continue;
                var pid = (int)Number(entry, owner, 0);
                var level = Number(entry, layer, 0);
                if (pid <= 0 || pid == Environment.ProcessId || Number(entry, alpha, 1) <= 0 || level < 0) continue;

                var value = CFDictionaryGetValue(entry, bounds.Handle);
                if (value == 0 || CGRectMakeWithDictionaryRepresentation(value, out var rect) == 0) continue;
                var frame = new PixelRect((int)rect.X, (int)rect.Y, (int)rect.Width, (int)rect.Height);
                var visible = frame.Intersect(screen);
                if (visible.Width <= 0 || visible.Height <= 0) continue;

                // Quartz reports window alpha, not the alpha of its pixels. A screen-wide
                // input overlay can have alpha 1 even when the desktop shows through it.
                // Retain ordinary full-screen apps, floating panels and small IME windows.
                if (level >= InputOverlayLevel && visible == screen) continue;
                result.Add(new Frame(pid, frame));
            }

            return result;
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            return [];
        }
    }

    /// <summary>
    /// Match the actual picked window, even when another window of the same app floats above
    /// it. Elements without a top-level frame belong to the surface hit by the original probe.
    /// </summary>
    public static SubjectCandidate Locate(SubjectCandidate subject, IReadOnlyList<Frame> windows)
    {
        if (windows.Count == 0) return subject;

        var owner = -1;
        for (var index = 0; index < windows.Count; index++)
        {
            var frame = windows[index];
            if (subject.ProcessId is { } pid && frame.ProcessId != pid || !frame.Bounds.Contains(subject.ProbePoint)) continue;
            if (owner < 0) owner = index;
            if (subject.Mode != ScreenSelectionMode.Window) break;
            if (Math.Abs(frame.Bounds.X - subject.Bounds.X) > 2 || Math.Abs(frame.Bounds.Y - subject.Bounds.Y) > 2 ||
                Math.Abs(frame.Bounds.Width - subject.Bounds.Width) > 2 || Math.Abs(frame.Bounds.Height - subject.Bounds.Height) > 2) continue;

            owner = index;
            break;
        }

        // A stale pick or a desktop surface has no on-screen owner.
        if (owner < 0) return subject with { FrameBounds = default(PixelRect) };
        var target = windows[owner].Bounds.Intersect(subject.Bounds);
        var blockers = new List<PixelRect>();
        for (var index = 0; index < owner; index++)
        {
            var overlap = windows[index].Bounds.Intersect(target);
            if (overlap is { Width: > 0, Height: > 0 }) blockers.Add(overlap);
        }

        return subject with { FrameBounds = target, Occluders = blockers };
    }

    private static Reference Key(string name) => new(CFStringCreateWithCString(0, name, 0x08000100));

    private static double Number(nint entry, Reference key, double fallback)
    {
        var number = CFDictionaryGetValue(entry, key.Handle);
        const int doubleType = 13;
        return number != 0 && CFNumberGetValue(number, doubleType, out var value) != 0 ? value : fallback;
    }

    private readonly record struct Reference(nint Handle) : IDisposable
    {
        public void Dispose()
        {
            if (Handle != 0) CFRelease(Handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public double X, Y, Width, Height;
    }

    [DllImport(Quartz)] private static extern nint CGWindowListCopyWindowInfo(uint options, uint window);
    [DllImport(Quartz)] private static extern byte CGRectMakeWithDictionaryRepresentation(nint value, out NativeRect rect);
    [DllImport(CF)] private static extern nint CFStringCreateWithCString(nint allocator, string value, uint encoding);
    [DllImport(CF)] private static extern nint CFArrayGetCount(nint array);
    [DllImport(CF)] private static extern nint CFArrayGetValueAtIndex(nint array, nint index);
    [DllImport(CF)] private static extern nint CFDictionaryGetValue(nint dictionary, nint key);
    [DllImport(CF)] private static extern byte CFNumberGetValue(nint number, nint type, out double value);
    [DllImport(CF)] private static extern void CFRelease(nint handle);
}
