using System.Buffers;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Threading.RateLimiting;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ShiroBot.AvaloniaSdk;
using ShiroBot.SDK.Plugin;

// ReSharper disable once CheckNamespace
namespace ShiroBot.Integrations.Avalonia;

/// <summary>
///     在 Avalonia.UI 线程串行布局和绘制。独立的 Skia 位图由后台线程独占、编码并释放。
/// </summary>
internal sealed class AxamlRenderer : IAvaloniaRenderContext
{
    private static readonly string TempRoot =
        Path.Combine(Path.GetTempPath(), "shirobot-render");

    private static readonly PngBitmapEncoderOptions PngOptions = new() { CompressionLevel = CompressionLevel.Fastest };
    private static readonly SemaphoreSlim DrawGate = new(1, 1);
    // One permit per MiB of raw pixels. Charge at least one worker's share for small images.
    // An oversized image can still render, but must have the entire budget to itself.
    private static readonly ConcurrencyLimiter FrameBudget = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = RenderFramePool.BudgetMiB,
        QueueLimit = RenderFramePool.BudgetMiB // Only the holder of DrawGate can wait for pixels.
    });

    public Task<byte[]> RenderPngAsync(
        string axaml,
        object? dataContext = null,
        AxamlRenderOptions? options = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(axaml)) throw new ArgumentException("AXAML 文本不能为空。", nameof(axaml));

        var opts = options ?? AxamlRenderOptions.Default;
        return RenderInternalAsync(
            () =>
            {
                if (AvaloniaRuntimeXamlLoader.Load(axaml) is not Control control)
                    throw new InvalidOperationException(
                        "AXAML 顶层节点必须是 Avalonia.Controls.Control 的子类。");

                if (dataContext is not null) control.DataContext = dataContext;

                return control;
            },
            opts.Dpi,
            opts.Theme,
            SavePngBytes,
            ct);
    }

    public async Task<byte[]> RenderPngFromFileAsync(
        string axamlPath,
        object? dataContext = null,
        AxamlRenderOptions? options = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(axamlPath)) throw new ArgumentException("AXAML 文件路径不能为空。", nameof(axamlPath));

        var text = await File.ReadAllTextAsync(axamlPath, ct).ConfigureAwait(false);
        return await RenderPngAsync(text, dataContext, options, ct).ConfigureAwait(false);
    }

    public async Task<string> RenderPngToFileUriAsync(
        string axaml,
        object? dataContext = null,
        AxamlRenderOptions? options = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(axaml)) throw new ArgumentException("AXAML 文本不能为空。", nameof(axaml));
        var opts = options ?? AxamlRenderOptions.Default;
        return await RenderInternalAsync(() =>
        {
            if (AvaloniaRuntimeXamlLoader.Load(axaml) is not Control control)
                throw new InvalidOperationException("AXAML 顶层节点必须是 Control。");
            if (dataContext is not null) control.DataContext = dataContext;
            return control;
        }, opts.Dpi, opts.Theme, frame => SavePngFile(frame, ct), ct).ConfigureAwait(false);
    }

    public Task<byte[]> RenderControlPngAsync<TControl>(
        object? dataContext = null,
        ControlRenderOptions? options = null,
        CancellationToken ct = default)
        where TControl : Control, new()
    {
        var opts = options ?? ControlRenderOptions.Default;
        return RenderInternalAsync(
            () =>
            {
                var control = new TControl();
                if (dataContext is not null) control.DataContext = dataContext;

                return control;
            },
            opts.Dpi,
            opts.Theme,
            SavePngBytes,
            ct);
    }

    public async Task<string> RenderControlPngToFileUriAsync<TControl>(
        object? dataContext = null,
        ControlRenderOptions? options = null,
        CancellationToken ct = default)
        where TControl : Control, new()
    {
        var opts = options ?? ControlRenderOptions.Default;
        return await RenderInternalAsync(() =>
        {
            var control = new TControl();
            if (dataContext is not null) control.DataContext = dataContext;
            return control;
        }, opts.Dpi, opts.Theme, frame => SavePngFile(frame, ct), ct).ConfigureAwait(false);
    }

    private static async Task<TResult> RenderInternalAsync<TResult>(
        Func<Control> controlFactory,
        double dpi,
        RenderTheme theme,
        Func<RenderTargetBitmap, TResult> save,
        CancellationToken ct)
    {
        if (!IsFinitePositive(dpi)) throw new ArgumentOutOfRangeException(nameof(dpi), "DPI 必须为有限正数。");

        RenderTargetBitmap? frame = null;
        RenderFramePool? pool = null;
        var reusable = false;
        RateLimitLease? lease = null;
        try
        {
            await DrawGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                AvaloniaIntegration.EnsureInitialized();
                await Dispatcher.UIThread.InvokeAsync(DrawAsync, DispatcherPriority.Render).ConfigureAwait(false);
            }
            finally
            {
                DrawGate.Release();
            }

            // A completed dispatcher task may resume inline on the UI thread.
            if (Dispatcher.UIThread.CheckAccess())
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            ct.ThrowIfCancellationRequested();
            var result = save(frame!);
            reusable = true;
            return result;
        }
        finally
        {
            try
            {
                if (pool is null) frame?.Dispose();
                else if (frame is not null) pool.Return(frame, reusable);
            }
            finally { lease?.Dispose(); }
        }

        async Task DrawAsync()
        {
            AvaloniaHostBootstrapper.MarkRendering();
            ct.ThrowIfCancellationRequested();
            AvaloniaIntegration.ApplyRenderTheme(theme);

            var content = controlFactory()
                          ?? throw new InvalidOperationException("控件工厂返回了 null。");

            var host = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                ClipToBounds = false
            };
            host.Children.Add(content);

            var window = new Window
            {
                Width = 1,
                Height = 1,
                Content = host
            };

            try
            {
                // 在 Window 上调 Show 让 visual tree attach + style/font/template 应用 + layout 计算。
                // Headless 平台的 Window.Show 不会真的弹窗。
                window.Show();

                var constraint = ResolveMeasureConstraint(content);
                content.Measure(constraint);
                var desired = content.DesiredSize;
                if (double.IsNaN(desired.Width) || double.IsInfinity(desired.Width) || desired.Width <= 0 ||
                    double.IsNaN(desired.Height) || double.IsInfinity(desired.Height) || desired.Height <= 0)
                    throw new InvalidOperationException(
                        "无法自动确定渲染尺寸。请在 AXAML 根控件上设置有限的 Width/Height，或确保内容能计算出有限的 DesiredSize。");

                var finalWidth =
                    ResolveFinalAxisSize(content.Width, content.MinWidth, content.MaxWidth, desired.Width);
                var finalHeight = ResolveFinalAxisSize(content.Height, content.MinHeight, content.MaxHeight,
                    desired.Height);

                // Wait while the headless window is still 1x1. Never block the dispatcher or
                // leave a full-size window available for an extra headless frame while waiting.
                var renderScale = dpi / 96d;
                var pixelWidth = checked((int)Math.Ceiling(finalWidth * renderScale));
                var pixelHeight = checked((int)Math.Ceiling(finalHeight * renderScale));
                var pixels = new PixelSize(pixelWidth, pixelHeight);
                lease = await FrameBudget.AcquireAsync(RenderFramePool.Charge(pixels), ct);
                if (!lease.IsAcquired) throw new InvalidOperationException("无法分配渲染位图预算。");
                Dispatcher.UIThread.VerifyAccess();
                ct.ThrowIfCancellationRequested();

                content.Width = finalWidth;
                content.Height = finalHeight;
                host.Width = finalWidth;
                host.Height = finalHeight;
                window.Width = finalWidth;
                window.Height = finalHeight;

                // 强制布局更新到目标尺寸。
                var size = new Size(finalWidth, finalHeight);
                host.Measure(size);
                host.Arrange(new Rect(size));
                window.Measure(size);
                window.Arrange(new Rect(size));
                window.UpdateLayout();

                // 直接按目标 DPI 渲染，而不是 96 DPI 排版后用 Viewbox 放大：
                // ImageBrush 等画刷会按排版尺寸先栅格化，Viewbox 放大后头像、图标会糊成马赛克。
                pool = AvaloniaHostBootstrapper.Frames;
                var resolution = new Vector(dpi, dpi);
                frame = pool?.Rent(pixels, resolution) ?? new RenderTargetBitmap(pixels, resolution);
                // Render opens a clearing drawing context, including for transparent controls.
                frame.Render(host);
            }
            finally
            {
                content.DataContext = null;
                host.Children.Clear();
                window.Content = null;
                window.Close();
                AvaloniaHostBootstrapper.MarkRendering();
            }
        }
    }

    private static Size ResolveMeasureConstraint(Control control)
    {
        var width = ResolveWidthMeasureConstraint(control.Width, control.MaxWidth);
        var height = ResolveHeightMeasureConstraint(control.Height, control.MaxHeight);
        return new Size(width, height);
    }

    private static double ResolveWidthMeasureConstraint(double value, double max)
    {
        if (IsFinitePositive(value)) return value;
        return IsFinitePositive(max) ? max : double.PositiveInfinity;
    }

    private static double ResolveHeightMeasureConstraint(double value, double max)
    {
        if (IsFinitePositive(value)) return value;
        return IsFinitePositive(max) ? max : double.PositiveInfinity;
    }

    private static bool IsFinitePositive(double value)
    {
        return !double.IsNaN(value) && !double.IsInfinity(value) && value > 0;
    }

    private static double ResolveFinalAxisSize(double value, double min, double max, double desired)
    {
        if (IsFinitePositive(value)) return value;

        var result = desired;
        if (IsFinitePositive(min)) result = Math.Max(result, min);
        if (IsFinitePositive(max)) result = Math.Min(result, max);
        return result;
    }

    private static byte[] SavePngBytes(RenderTargetBitmap frame)
    {
        if (SkiaPngEncoder.TryEncode(frame) is { } encoded) return encoded;

        // The reader runs after Save, so synchronous writes must never pause for it.
        var pipe = new Pipe(OutputBufferOptions);
        try
        {
            using (var stream = pipe.Writer.AsStream())
                frame.Save(stream, PngOptions);
            if (!pipe.Reader.TryRead(out var result) || result.Buffer.IsEmpty)
                throw new InvalidOperationException("PNG 编码未产生数据。");
            return result.Buffer.ToArray();
        }
        finally
        {
            pipe.Reader.Complete();
        }
    }

    private static readonly PipeOptions OutputBufferOptions = new(pauseWriterThreshold: 0, resumeWriterThreshold: 0,
        minimumSegmentSize: 16384, useSynchronizationContext: false);

    private static string SavePngFile(RenderTargetBitmap frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(TempRoot);
        var path = Path.Combine(TempRoot, $"{Guid.NewGuid():N}.png");
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 16384))
            {
                if (!SkiaPngEncoder.TryWrite(frame, stream, ct)) frame.Save(stream, PngOptions);
            }

            ct.ThrowIfCancellationRequested();
            return new Uri(path).AbsoluteUri;
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }
}
