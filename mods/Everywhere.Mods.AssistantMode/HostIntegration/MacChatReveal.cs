using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Opens or contracts the real AppKit chat surface through a rounded mask. Both windows keep their final
/// layout and backing resolution. Core Animation owns the frame clock, including when the
/// UI thread is busy binding messages. Only use an unmasked, transparent content layer.
/// </summary>
internal sealed class MacChatReveal : IDisposable
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string AnimationKey = "pasical.assistant-mode.reveal";
    private readonly nint _incoming;
    private readonly double _alpha;
    private nint _shadowOwner;
    private nint _chat;
    private nint _answer;
    private nint _mask;
    private bool _isDisposed;

    private MacChatReveal(nint window)
    {
        _incoming = Get(window, "retain");
        _alpha = Number(window, Selector("alphaValue"));
        SetNumber(window, Selector("setAlphaValue:"), 0);
    }

    /// <summary>
    /// Suppress the whole native surface, including the acrylic backdrop, before showing the arriving window.
    /// </summary>
    public static MacChatReveal? Prepare(Window incoming)
    {
        // objc_msgSend returns CGRect in registers on Apple Silicon. Intel uses a different ABI.
        var handle = incoming.TryGetPlatformHandle();
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64 ||
            handle is not IMacOSTopLevelPlatformHandle ||
            handle.Handle == 0) return null;

        return new MacChatReveal(handle.Handle);
    }

    /// <summary>
    /// The chat is always the larger surface. Mask that layer in either direction and
    /// crossfade the content without ever resizing either native window during playback.
    /// </summary>
    public bool Start(Window answer, Window chat, PixelRect compact, PixelRect expanded, double chatRadius, TimeSpan duration)
    {
        if (_isDisposed || _mask != 0 || !answer.IsVisible || !chat.IsVisible || !expanded.Contains(compact) ||
            chat.TryGetPlatformHandle()?.Handle is not { } chatHandle || chatHandle == 0 ||
            answer.TryGetPlatformHandle()?.Handle is not { } answerHandle || answerHandle == 0) return false;

        var shrinking = _incoming == answerHandle;
        if (!shrinking && _incoming != chatHandle) return false;
        var root = Get(Get(chatHandle, "contentView"), "layer");
        var panel = Get(Get(answerHandle, "contentView"), "layer");
        if (root == 0 || panel == 0 || Get(root, "mask") != 0 || Flag(chatHandle, Selector("isOpaque"))) return false;
        var bounds = ReadRect(root, Selector("bounds"));
        var scale = chat.DesktopScaling;
        if (Math.Abs(bounds.Width * scale - expanded.Width) > 1 || Math.Abs(bounds.Height * scale - expanded.Height) > 1) return false;

        var mask = Get(ObjClass("CALayer"), "layer");
        var color = Get(Get(ObjClass("NSColor"), "blackColor"), "CGColor");
        if (mask == 0 || color == 0) return false;
        _chat = Get(root, "retain");
        _answer = Get(panel, "retain");
        _mask = Get(mask, "retain");

        var x = Anchor(compact.X - expanded.X, expanded.Width - compact.Width);
        var y = Anchor(compact.Y - expanded.Y, expanded.Height - compact.Height);
        if (!Flag(root, Selector("isGeometryFlipped"))) y = 1 - y;
        var start = new NativeRect(0, 0, compact.Width / scale, compact.Height / scale);
        var end = new NativeRect(0, 0, bounds.Width, bounds.Height);
        var startRadius = AssistantLayout.PanelCornerRadius;
        var endRadius = chatRadius;
        if (shrinking)
        {
            (start, end) = (end, start);
            (startRadius, endRadius) = (endRadius, startRadius);
        }

        var seconds = duration.TotalSeconds;
        var curve = Timing(ObjClass("CAMediaTimingFunction"), Selector("functionWithControlPoints::::"), 0.33f, 0, 0.27f, 1f);
        if (Flag(chatHandle, Selector("hasShadow")))
        {
            _shadowOwner = Get(chatHandle, "retain");
            Set(chatHandle, "setHasShadow:", 0);
        }

        var transaction = ObjClass("CATransaction");
        Get(transaction, "begin");
        try
        {
            Set(transaction, "setDisableActions:", 1);
            Set(mask, "setBackgroundColor:", color);
            SetPoint(mask, Selector("setAnchorPoint:"), new NativePoint(x, y));
            SetPoint(mask, Selector("setPosition:"), new NativePoint(bounds.X + x * bounds.Width, bounds.Y + y * bounds.Height));
            SetRect(mask, Selector("setBounds:"), end);
            SetNumber(mask, Selector("setCornerRadius:"), endRadius);
            Set(root, "setMask:", mask);
            // Explicitly align the layers to one media clock. Automatic layer-local start times
            // can rewind the first presentation frame when AppKit flushes the opening transaction.
            var startTime = CACurrentMediaTime() + 1d / 120;
            Animate(startTime, mask, "bounds", RectValue(start), RectValue(end), seconds, curve);
            Animate(startTime, mask, "cornerRadius", Value(startRadius), Value(endRadius), seconds, curve);
            // During contraction keep the outer chrome visible until the mask has mostly
            // closed. Start the answer earlier to avoid a dip in the overlapping content.
            var incoming = shrinking ? panel : root;
            var outgoing = shrinking ? root : panel;
            Animate(startTime + seconds * (shrinking ? 0.13 : 0), incoming, "opacity", Value(0), Value(1), seconds * 0.62,
                Timing(ObjClass("CAMediaTimingFunction"), Selector("functionWithControlPoints::::"), 0.22f, 0, 0.25f, 1));
            Animate(startTime + seconds * (shrinking ? 0.40 : 0.16), outgoing, "opacity", Value(1), Value(0), seconds * 0.54, curve);
        }
        finally
        {
            Get(transaction, "commit");
        }

        SetNumber(_incoming, Selector("setAlphaValue:"), _alpha);
        return true;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        if (_mask != 0)
        {
            var transaction = ObjClass("CATransaction");
            Get(transaction, "begin");
            try
            {
                Set(transaction, "setDisableActions:", 1);
                if (Get(_chat, "mask") == _mask) Set(_chat, "setMask:", 0);
                Set(_chat, "removeAnimationForKey:", Text(AnimationKey));
                Set(_answer, "removeAnimationForKey:", Text(AnimationKey));
            }
            finally
            {
                Get(transaction, "commit");
                Get(_mask, "release");
                Get(_answer, "release");
                Get(_chat, "release");
            }
            if (_shadowOwner != 0)
            {
                Set(_shadowOwner, "setHasShadow:", 1);
                Get(_shadowOwner, "release");
            }
        }

        SetNumber(_incoming, Selector("setAlphaValue:"), _alpha);
        Get(_incoming, "release");
    }

    private static double Anchor(int offset, int travel) => travel > 0 ? Math.Clamp((double)offset / travel, 0, 1) : 0.5;

    private static void Animate(double startTime, nint layer, string property, nint from, nint to, double duration, nint curve)
    {
        var animation = Send(ObjClass("CABasicAnimation"), Selector("animationWithKeyPath:"), Text(property));
        Set(animation, "setFromValue:", from);
        Set(animation, "setToValue:", to);
        Set(animation, "setTimingFunction:", curve);
        SetNumber(animation, Selector("setBeginTime:"), startTime);
        SetNumber(animation, Selector("setDuration:"), duration);
        Set(animation, "setRemovedOnCompletion:", 0);
        Set(animation, "setFillMode:", Text("both"));
        AddAnimation(layer, Selector("addAnimation:forKey:"), animation, property == "opacity" ? Text(AnimationKey) : Text(property));
    }

    private static nint Get(nint root, string selector) => Send(root, Selector(selector));
    private static void Set(nint root, string selector, nint value) => Send(root, Selector(selector), value);
    private static nint Text(string value) => StringValue(ObjClass("NSString"), Selector("stringWithUTF8String:"), value);
    private static nint Value(double value) => Box(ObjClass("NSNumber"), Selector("numberWithDouble:"), value);
    private static nint RectValue(NativeRect rect) => BoxRect(ObjClass("NSValue"), Selector("valueWithRect:"), rect);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(double X, double Y);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativeRect(double X, double Y, double Width, double Height);

    [DllImport("/System/Library/Frameworks/QuartzCore.framework/QuartzCore")] private static extern double CACurrentMediaTime();
    [DllImport(ObjC, EntryPoint = "objc_getClass")] private static extern nint ObjClass(string name);
    [DllImport(ObjC, EntryPoint = "sel_registerName")] private static extern nint Selector(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint obj, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint obj, nint sel, nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern double Number(nint obj, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SetNumber(nint obj, nint sel, double value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Box(nint obj, nint sel, double value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint BoxRect(nint obj, nint sel, NativeRect rect);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern NativeRect ReadRect(nint obj, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SetRect(nint obj, nint sel, NativeRect rect);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SetPoint(nint obj, nint sel, NativePoint point);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] private static extern bool Flag(nint obj, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint StringValue(nint obj, nint sel, string value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Timing(nint obj, nint sel, float x, float y, float u, float v);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void AddAnimation(nint obj, nint sel, nint animation, nint key);
}
