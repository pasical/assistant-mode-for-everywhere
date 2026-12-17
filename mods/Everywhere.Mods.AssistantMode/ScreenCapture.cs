using Avalonia;
using Avalonia.Media.Imaging;
using Everywhere.Automation;
using Everywhere.Chat;
using Everywhere.Extensions;
using Everywhere.I18N;
using Everywhere.Mods.AssistantMode.HostIntegration;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.Storage;
using SkiaSharp;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Holds one screen as it looked before any assistant surface appeared.
/// </summary>
/// <remarks>
/// <para>
/// The capture is taken while no assistant window is visible, so the whole-screen context, circled cut-outs and
/// selection thumbnails never contain the assistant itself. Captures taken later, when a message is sent, would show
/// the assistant's own windows on top of the content the user asked about.
/// </para>
/// <para>
/// The bitmap is owned by the instance. Image operations may run on any thread; disposal belongs to the owner.
/// </para>
/// </remarks>
public sealed class ScreenCapture : IDisposable
{
    /// <summary>
    /// Gets the captured region in platform desktop coordinates.
    /// </summary>
    public PixelRect Bounds { get; }

    /// <summary>
    /// Gets the captured pixels.
    /// </summary>
    public SKImage Image { get; }

    internal bool IsLocal { get; private init; }

    private ScreenCapture(PixelRect bounds, SKImage image)
    {
        Bounds = bounds;
        Image = image;
    }

    /// <summary>
    /// Captures the screen locally on macOS when available or through the Automation Host. Returns <see langword="null"/> when the
    /// platform cannot capture it.
    /// </summary>
    public static async Task<ScreenCapture?> CaptureAsync(
        ChatVisualService visualService,
        PixelRect screenBounds,
        CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsMacOS())
        {
            var local = await Task.Run(() => MacScreenCapture.TryCapture(screenBounds), cancellationToken);
            if (local is not null)
            {
                if (!cancellationToken.IsCancellationRequested) return new ScreenCapture(screenBounds, local) { IsLocal = true };
                local.Dispose();
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        var center = new PixelPoint(screenBounds.Center.X, screenBounds.Center.Y);
        using var anchor = await visualService.AcquireAnchorAsync(
            VisualElementLocator.FromPoint(center),
            VisualElementResolution.Screen,
            cancellationToken: cancellationToken);
        if (anchor is null) return null;

        using var capture = await visualService.AcquisitionContext.CaptureAnchorAsync(anchor, cancellationToken).ConfigureAwait(false);
        if (capture.Bounds.Width <= 0 || capture.Bounds.Height <= 0 || capture.ToSKImage() is not { } image) return null;

        return new ScreenCapture(capture.Bounds, image);
    }

    /// <summary>
    /// Crops a desktop rectangle, clipped to the capture. Returns <see langword="null"/> when nothing remains.
    /// </summary>
    public SKImage? Crop(PixelRect bounds)
    {
        var source = ToImageRect(bounds);
        return source.IsEmpty ? null : Image.Subset(source);
    }

    /// <summary>
    /// Round outward at both ends. Truncating an origin on a monitor left of the primary display
    /// otherwise shifts the crop and may cut off the last column of a fractional-scale selection.
    /// </summary>
    internal static PixelRect GetPolygonBounds(IReadOnlyList<Point> polygon, double margin)
    {
        var left = (int)Math.Floor(polygon.Min(static point => point.X) - margin);
        var top = (int)Math.Floor(polygon.Min(static point => point.Y) - margin);
        var right = (int)Math.Ceiling(polygon.Max(static point => point.X) + margin);
        var bottom = (int)Math.Ceiling(polygon.Max(static point => point.Y) + margin);
        return new PixelRect(left, top, right - left, bottom - top);
    }

    /// <summary>
    /// Cuts the area enclosed by a desktop polygon out of the capture: pixels outside the polygon become transparent
    /// and the result is cropped to the polygon's bounds plus a margin.
    /// </summary>
    /// <param name="polygon">The closed outline in platform desktop coordinates.</param>
    /// <param name="margin">The margin around the outline in desktop units.</param>
    public SKImage? CutOut(IReadOnlyList<Point> polygon, double margin)
    {
        if (polygon.Count < 3) return null;

        var region = ToImageRect(GetPolygonBounds(polygon, margin));
        if (region.IsEmpty) return null;

        var scaleX = Image.Width / (double)Bounds.Width;
        var scaleY = Image.Height / (double)Bounds.Height;
        using var surface = SKSurface.Create(new SKImageInfo(region.Width, region.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface is null) return null;

        using var builder = new SKPathBuilder();
        for (var index = 0; index < polygon.Count; index++)
        {
            var point = new SKPoint(
                (float)((polygon[index].X - Bounds.X) * scaleX - region.Left),
                (float)((polygon[index].Y - Bounds.Y) * scaleY - region.Top));
            if (index == 0) builder.MoveTo(point);
            else builder.LineTo(point);
        }

        builder.Close();
        using var path = builder.Detach();
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Save();
        canvas.ClipPath(path, antialias: true);
        canvas.DrawImage(Image, -region.Left, -region.Top, new SKSamplingOptions(SKFilterMode.Linear));
        canvas.Restore();
        return surface.Snapshot();
    }

    /// <summary>
    /// Downsamples the picked region directly into the flight bitmap. Never PNG-encode or decode the
    /// original (potentially full-screen) image on the input thread.
    /// </summary>
    public static Bitmap ToThumbnail(SKImage image, int maximumSize)
    {
        var scale = Math.Min(1d, maximumSize / (double)Math.Max(image.Width, image.Height));
        var width = Math.Max(1, (int)Math.Round(image.Width * scale));
        var height = Math.Max(1, (int)Math.Round(image.Height * scale));
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var pixels = new SKBitmap(info);
        using var canvas = new SKCanvas(pixels);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(image, new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear));
        return new Bitmap(
            Avalonia.Platform.PixelFormat.Bgra8888,
            Avalonia.Platform.AlphaFormat.Premul,
            pixels.GetPixels(),
            new PixelSize(width, height),
            new Vector(96, 96),
            pixels.RowBytes);
    }

    /// <summary>
    /// Stores an image in the host's blob storage, as the chat window's own screenshot command does, and returns a
    /// chat attachment referring to it.
    /// </summary>
    /// <param name="blobStorage">The host blob storage.</param>
    /// <param name="image">The image to store.</param>
    /// <param name="headerKey">The attachment title shown in the input.</param>
    /// <param name="description">Extra context passed to the model with the image.</param>
    /// <param name="cancellationToken">Cancels storing.</param>
    public static async Task<FileAttachment> StoreAsync(
        IBlobStorage blobStorage,
        SKImage image,
        IDynamicLocaleKey headerKey,
        string? description,
        CancellationToken cancellationToken)
    {
        using var data = await Task.Run(() => EncodePng(image), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await using var stream = data.AsStream();
        var blob = await blobStorage.StorageBlobAsync(stream, "image/png", cancellationToken: cancellationToken);
        return new FileAttachment(headerKey, blob.LocalPath, blob.Sha256, blob.MimeType, description);
    }

    private static SKData EncodePng(SKImage image)
    {
        // Desktop rows usually have similar neighbors. Avoid five filter trials per row and
        // expensive compression on large captures. PeekPixels borrows the existing raster.
        if ((long)image.Width * image.Height >= 1_000_000)
        {
            using var pixels = image.PeekPixels();
            if (pixels?.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Up, 1)) is { } fast) return fast;
        }

        return image.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidOperationException("Failed to encode the captured image.");
    }

    /// <inheritdoc />
    public void Dispose() => Image.Dispose();

    private SKRectI ToImageRect(PixelRect bounds)
    {
        var clipped = bounds.Intersect(Bounds);
        if (clipped.Width <= 0 || clipped.Height <= 0) return SKRectI.Empty;

        var scaleX = Image.Width / (double)Bounds.Width;
        var scaleY = Image.Height / (double)Bounds.Height;
        var left = (int)Math.Floor((clipped.X - Bounds.X) * scaleX);
        var top = (int)Math.Floor((clipped.Y - Bounds.Y) * scaleY);
        var right = Math.Min(Image.Width, (int)Math.Ceiling((clipped.Right - Bounds.X) * scaleX));
        var bottom = Math.Min(Image.Height, (int)Math.Ceiling((clipped.Bottom - Bounds.Y) * scaleY));
        return right > left && bottom > top ? new SKRectI(left, top, right, bottom) : SKRectI.Empty;
    }
}
