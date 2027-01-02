using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ShiroBot.Integrations.Avalonia;
using ShiroBot.SDK.Plugin;
using SkiaSharp;

namespace ShiroBot.Verification;

internal static class AvaloniaFrameVerification
{
    internal static async Task RunAsync(IRenderContext renderer)
    {
        await Dispatcher.UIThread.InvokeAsync(CheckPool);
        await Dispatcher.UIThread.InvokeAsync(CheckEncoding);
        const string solid = "<Border xmlns='https://github.com/avaloniaui' Width='48' Height='32' Background='Red'/>";
        const string clear = "<Border xmlns='https://github.com/avaloniaui' Width='48' Height='32'/>";
        const string half = "<Border xmlns='https://github.com/avaloniaui' Width='96' Height='64' Background='#8000FF00'/>";
        // Deliberately use identical physical sizes with different scales and alpha values.
        var cases = new (string Text, double Dpi, SKColor Color)[]
        {
            (solid, 192, SKColors.Red), (clear, 192, new SKColor(0, 0, 0, 0)),
            (half, 96, new SKColor(0, 255, 0, 128))
        };
        async Task Check(int i)
        {
            var (text, dpi, color) = cases[i % cases.Length];
            var png = await renderer.RenderPngAsync(text, options: new AxamlRenderOptions(Dpi: dpi));
            using var bitmap = SKBitmap.Decode(png);
            if (bitmap.Width != 96 || bitmap.Height != 64 || bitmap.Pixels.Any(pixel => pixel != color))
                throw new Exception($"Unexpected scale, alpha or stale pixels for frame {i}.");
        }
        await Check(0);
        await Check(1);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(Check));
        Console.WriteLine("PASS frame reuse, idle trim, scale, alpha and mixed concurrent rendering.");
    }

    private static void CheckEncoding()
    {
        using var frame = new RenderTargetBitmap(new PixelSize(37, 25), new Vector(96, 96));
        using (var context = frame.CreateDrawingContext())
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(120, 38, 100, 250)), null, new Rect(1, 2, 30, 20));
        using var reference = new MemoryStream();
        frame.Save(reference, PngBitmapEncoderOptions.Default);
        var png = SkiaPngEncoder.TryEncode(frame) ?? throw new Exception("Skia surface was unavailable.");
        using var actual = SKBitmap.Decode(png);
        using var expected = SKBitmap.Decode(reference.ToArray());
        if (!actual.Bytes.AsSpan().SequenceEqual(expected.Bytes))
            throw new Exception("Skia encoding changed semi-transparent pixels.");

        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 4096,
            FileOptions.DeleteOnClose);
        using var readOnly = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            SkiaPngEncoder.TryWrite(frame, readOnly, default);
            throw new Exception("Native encoder swallowed a file write failure.");
        }
        catch (NotSupportedException) { }
        try
        {
            SkiaPngEncoder.TryWrite(frame, file, new CancellationToken(true));
            throw new Exception("Native encoder ignored cancellation.");
        }
        catch (OperationCanceledException) { }
        if (file.Length != 0 || !SkiaPngEncoder.TryWrite(frame, file, default))
            throw new Exception("Streaming encoder did not recover after cancellation.");
        file.Position = 0;
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        if (!bytes.AsSpan().SequenceEqual(png)) throw new Exception("Streaming encoder changed the PNG.");
    }

    private static void CheckPool()
    {
        var clock = new Clock();
        var pressure = false;
        using var pool = new RenderFramePool(clock, () => pressure);
        var size = new PixelSize(50, 40);
        var dpi = new Vector(96, 96);
        if (RenderFramePool.Capacity >= 2)
        {
            var extra = pool.Rent(size, dpi);
            var recent = pool.Rent(size, dpi);
            pool.Return(extra, true);
            pool.Return(recent, true);
            clock.Now += TimeSpan.FromSeconds(1);
            pool.Trim();
            var hot = pool.Rent(size, dpi);
            var replacement = pool.Rent(size, dpi);
            if (!ReferenceEquals(hot, recent) || ReferenceEquals(extra, replacement))
                throw new Exception("After a burst only the most recent bitmap should remain.");
            pool.Return(hot, true);
            pool.Return(replacement, false);
        }
        var first = pool.Rent(size, dpi);
        pool.Return(first, true);
        var second = pool.Rent(size, dpi);
        if (!ReferenceEquals(first, second)) throw new Exception("Same-sized frame was not reused.");
        pool.Return(second, true);
        var scaled = pool.Rent(size, new Vector(192, 192));
        if (ReferenceEquals(second, scaled)) throw new Exception("Pooled frame retained a different DPI.");
        pool.Return(scaled, true);
        clock.Now += TimeSpan.FromSeconds(5);
        pool.Trim();
        var fresh = pool.Rent(size, new Vector(192, 192));
        if (ReferenceEquals(fresh, scaled)) throw new Exception("An expired frame was reused.");
        pool.Return(fresh, false);
        var afterFailure = pool.Rent(size, new Vector(192, 192));
        if (ReferenceEquals(fresh, afterFailure)) throw new Exception("A failed frame was cached.");
        pressure = true;
        pool.Return(afterFailure, true);
        var last = pool.Rent(size, new Vector(192, 192));
        if (ReferenceEquals(last, afterFailure)) throw new Exception("A frame was retained under pressure.");
        pressure = false;
        pool.Dispose();
        pool.Return(last, true); // Shutdown can race with the last encoder.
    }

    private sealed class Clock : TimeProvider
    {
        internal TimeSpan Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }
}
