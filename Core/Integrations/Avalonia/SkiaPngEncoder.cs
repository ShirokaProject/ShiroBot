using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace ShiroBot.Integrations.Avalonia;

/// <summary>Borrow the rendered surface only for the duration of the synchronous Skia lease.</summary>
internal sealed class SkiaPngEncoder : ICustomDrawOperation
{
    private static readonly SKPngEncoderOptions Options = new(SKPngEncoderFilterFlags.Up, 1);
    private byte[]? _bytes;
    private readonly PngStream? _output;
    private bool _success;

    private SkiaPngEncoder(PixelSize size, PngStream? output)
    {
        Bounds = new Rect(0, 0, size.Width, size.Height);
        _output = output;
    }

    public Rect Bounds { get; }
    public bool HitTest(Point p) => false;
    public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
    public void Dispose() { }

    public void Render(ImmediateDrawingContext context)
    {
        using var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>()?.Lease();
        using var pixels = lease?.SkSurface?.PeekPixels();
        if (pixels is null || pixels.Width != Bounds.Width || pixels.Height != Bounds.Height) return;
        if (_output is null)
        {
            using var data = pixels.Encode(Options);
            if (data is not { Size: > 0 }) return;
            _bytes = data.AsSpan().ToArray();
            _success = true;
        }
        else
        {
            _success = pixels.Encode(_output, Options);
        }
    }

    internal static byte[]? TryEncode(RenderTargetBitmap frame)
    {
        var encoder = new SkiaPngEncoder(frame.PixelSize, null);
        return encoder.TryRender(frame) ? encoder._bytes : null;
    }

    internal static bool TryWrite(RenderTargetBitmap frame, FileStream stream, CancellationToken ct)
    {
        using var output = new PngStream(stream, ct);
        var success = new SkiaPngEncoder(frame.PixelSize, output).TryRender(frame);
        output.Error?.Throw();
        if (!success)
        {
            stream.SetLength(0);
            stream.Position = 0;
        }
        return success;
    }

    // Avalonia marks the lease API unstable. A missing or unreadable surface uses Bitmap.Save.
    private bool TryRender(RenderTargetBitmap frame)
    {
        try
        {
            using (var context = frame.CreateDrawingContext(clear: false))
                context.Custom(this);
            return _success;
        }
        catch (Exception ex) when (ex is NotSupportedException or MissingMemberException or TypeLoadException)
        {
            return false;
        }
    }

    // SkiaSharp 3.119's managed stream copies every native chunk into a rented array.
    // Consume it synchronously instead. Never let exceptions escape through a native callback.
    private sealed class PngStream(FileStream file, CancellationToken ct) : SKAbstractManagedWStream
    {
        private nint _written;
        internal ExceptionDispatchInfo? Error { get; private set; }

        protected override nint OnBytesWritten() => _written;

        protected override unsafe bool OnWrite(nint buffer, nint size)
        {
            if (Error is not null) return false;
            try
            {
                ct.ThrowIfCancellationRequested();
                // The buffer belongs to Skia and is valid only until this callback returns.
                file.Write(new ReadOnlySpan<byte>((void*)buffer, checked((int)size)));
                _written += size;
                return true;
            }
            catch (Exception ex)
            {
                Error = ExceptionDispatchInfo.Capture(ex);
                return false;
            }
        }

        protected override void OnFlush()
        {
            if (Error is not null) return;
            try { file.Flush(); }
            catch (Exception ex) { Error = ExceptionDispatchInfo.Capture(ex); }
        }
    }
}
