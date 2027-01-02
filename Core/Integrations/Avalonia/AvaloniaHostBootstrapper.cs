using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using ShiroBot.Terminal;

namespace ShiroBot.Integrations.Avalonia;

/// <summary>
///     在专属后台线程上启动 Avalonia headless dispatcher。整个进程只允许有一个实例。
/// </summary>
internal sealed class AvaloniaHostBootstrapper : IDisposable
{
    private static readonly Lock SingletonLock = new();
    private static AvaloniaHostBootstrapper? _current;
    private readonly TaskCompletionSource<bool> _readySignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _shutdownCts = new();

    private readonly Thread _uiThread;
    private readonly RenderFramePool _frames = new();
    internal static RenderFramePool? Frames => _current?._frames;
    private readonly AxamlTemplateCache _templates = new();
    internal static AxamlTemplateCache? Templates => _current?._templates;
    private bool _disposed;
    private IdleFontCache? _fontCache;

    private AvaloniaHostBootstrapper()
    {
        _uiThread = new Thread(UiThreadEntry)
        {
            IsBackground = true,
            Name = "Avalonia.UI"
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _frames.Dispose();

        try
        {
            _shutdownCts.Cancel();
        }
        catch
        {
            // ignore
        }

        // dispatcher 线程是后台线程，进程退出时会自动收掉，这里不强制 Join 避免阻塞退出。
        _shutdownCts.Dispose();

        lock (SingletonLock)
        {
            if (ReferenceEquals(_current, this)) _current = null;
        }
    }

    public static AvaloniaHostBootstrapper Start()
    {
        lock (SingletonLock)
        {
            if (_current is not null) throw new InvalidOperationException("Avalonia host 已经启动过一次，整个进程只允许一个实例。");

            var bootstrap = new AvaloniaHostBootstrapper();
            bootstrap._uiThread.Start();
            // 阻塞等到 dispatcher 就绪，避免后续 InvokeAsync 落在没初始化的 dispatcher 上。
            bootstrap._readySignal.Task.GetAwaiter().GetResult();
            _current = bootstrap;
            return bootstrap;
        }
    }

    private void UiThreadEntry()
    {
        try
        {
            var builder = AppBuilder.Configure<HeadlessHostApp>()
                .UseSkia()
                .ConfigureFonts(SystemFontConfiguration.Apply);
            var defaultFamily = Environment.GetEnvironmentVariable("SHIROBOT_DEFAULT_FONT_FAMILY");
            var emojiFamily = Environment.GetEnvironmentVariable("SHIROBOT_EMOJI_FONT_FAMILY");
            if (!string.IsNullOrWhiteSpace(defaultFamily) || !string.IsNullOrWhiteSpace(emojiFamily))
                builder.With(new FontManagerOptions
                {
                    DefaultFamilyName = string.IsNullOrWhiteSpace(defaultFamily) ? null : defaultFamily,
                    FontFallbacks = string.IsNullOrWhiteSpace(emojiFamily)
                        ? null
                        : [new FontFallback { FontFamily = new FontFamily(emojiFamily) }]
                });
            builder
                .UseHeadless(new AvaloniaHeadlessPlatformOptions
                {
                    UseHeadlessDrawing = false
                })
                .SetupWithoutStarting();

            _fontCache = new IdleFontCache(IdleFontCache.ConfiguredTimeout(),
                log: ConsoleOutput.Info);
            _fontCache.Start();

            _readySignal.TrySetResult(true);

            Dispatcher.UIThread.MainLoop(_shutdownCts.Token);
        }
        catch (OperationCanceledException)
        {
            // 正常停机路径。
        }
        catch (Exception ex)
        {
            _readySignal.TrySetException(ex);
        }
        finally
        {
            _templates.Clear();
            _fontCache?.Dispose();
        }
    }

    internal static void MarkRendering()
    {
        _current?._fontCache?.MarkUsed();
    }
}
