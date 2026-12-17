using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using SkiaSharp;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Capture the same on-screen Quartz rectangle as the macOS Automation Host, without a full
/// Retina image round trip through the host's transport. Only run on a worker with existing
/// screen-recording permission. Return null if the system no longer offers this capture API.
/// </summary>
internal static class MacScreenCapture
{
    private const string Quartz = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const uint OnScreenOnly = 1;
    private const uint PremultipliedFirstLittleEndian = 2 | 0x2000;

    public static SKImage? TryCapture(PixelRect bounds)
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(12) || bounds.Width <= 0 || bounds.Height <= 0) return null;
        try
        {
            if (!CGPreflightScreenCaptureAccess()) return null;
            var rect = new NativeRect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
            var source = CGWindowListCreateImage(rect, OnScreenOnly, 0, 0);
            if (source == 0) return null;
            try
            {
                return ConvertImage(source);
            }
            finally
            {
                CGImageRelease(source);
            }
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("macos12.0")]
    private static SKImage? ConvertImage(nint image)
    {
        var width = CGImageGetWidth(image);
        var height = CGImageGetHeight(image);
        // Keep the host path for unusually large virtual displays and invalid dimensions.
        if (width is 0 or > 16384 || height is 0 or > 16384 || width * height > 40_000_000) return null;

        var space = CGColorSpaceCreateDeviceRGB();
        if (space == 0) return null;
        try
        {
            // Let Quartz normalize display-specific formats directly into Skia-owned storage.
            using var bitmap = new SKBitmap((int)width, (int)height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var pixels = bitmap.GetPixels();
            if (pixels == 0) return null;
            var context = CGBitmapContextCreate(pixels, width, height, 8, (nuint)bitmap.RowBytes, space, PremultipliedFirstLittleEndian);
            if (context == 0) return null;
            try
            {
                CGContextDrawImage(context, new NativeRect(0, 0, width, height), image);
            }
            finally
            {
                CGContextRelease(context);
            }

            bitmap.SetImmutable();
            return SKImage.FromBitmap(bitmap);
        }
        finally
        {
            CGColorSpaceRelease(space);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativeRect(double X, double Y, double Width, double Height);

    [DllImport(Quartz)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGPreflightScreenCaptureAccess();
    [DllImport(Quartz)] private static extern nint CGWindowListCreateImage(NativeRect bounds, uint options, uint window, uint imageOptions);
    [DllImport(Quartz)] private static extern nuint CGImageGetWidth(nint image);
    [DllImport(Quartz)] private static extern nuint CGImageGetHeight(nint image);
    [DllImport(Quartz)] private static extern void CGImageRelease(nint image);
    [DllImport(Quartz)] private static extern nint CGColorSpaceCreateDeviceRGB();
    [DllImport(Quartz)] private static extern void CGColorSpaceRelease(nint space);
    [DllImport(Quartz)] private static extern nint CGBitmapContextCreate(nint pixels, nuint width, nuint height, nuint bitsPerComponent,
        nuint rowBytes, nint colorSpace, uint format);
    [DllImport(Quartz)] private static extern void CGContextDrawImage(nint context, NativeRect rect, nint image);
    [DllImport(Quartz)] private static extern void CGContextRelease(nint context);
}
