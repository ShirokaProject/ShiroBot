using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Context;
using ShiroBot.SDK.Abstractions;

namespace ShiroBot.Hosting.Http;

internal sealed class HostHttpServer(
    IOptions<ApiHostConfig> options,
    IEnumerable<IHostApiEndpoints> endpoints,
    WebHostContext webHostContext,
    ApiAccessGuard? accessGuard = null) : IHostedService, IAsyncDisposable
{
    private const string ApiCorsPolicyName = "ShiroBotApiCors";

    private WebApplication? _app;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_app is not null) return;
        var config = options.Value;
        if (!config.Enable) return;
        cancellationToken.ThrowIfCancellationRequested();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(Program).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        var listenUrls = GetListenUrls(config).ToArray();
        builder.WebHost.UseUrls(listenUrls);
        builder.WebHost.ConfigureKestrel(settings => settings.Limits.MaxRequestBodySize = PackageUploads.MaxBytes);
        builder.Services.AddCors(cors => cors.AddPolicy(ApiCorsPolicyName,
            policy => policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()
                .WithExposedHeaders(ApiAccessGuard.DeviceTokenHeader, "Content-Disposition")));
        // These instances belong to the process, not to the nested HTTP host.
        builder.Services.AddSingleton(webHostContext);
        var app = builder.Build();
        _app = app;
        try
        {
            app.UseCors(ApiCorsPolicyName);
            // After CORS so the browser may read the error body, before everything that can throw.
            app.Use((context, next) => ReportUnhandledErrorAsync(context, next, options.Value));
            app.UseWebSockets();
            if (config.EnableDashboard) MapDashboardAssets(app);
            var api = app.MapGroup("/api/v1");
            api.RequireApiKey(options, accessGuard);
            foreach (var module in endpoints) module.Map(api);
            app.MapFallback((HttpContext context, WebHostContext registry) => registry.HandleRequest(context));
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
            BotLog.Info("宿主 API 服务已启动: " + string.Join(", ", listenUrls));
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var app = Interlocked.Exchange(ref _app, null);
        if (app is null) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await app.StopAsync(deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);

    private static void MapDashboardAssets(WebApplication app)
    {
        const string dashboardPath = "/dashboard";
        const string resourcePrefix = "Assets.dashboard.";
        var assembly = typeof(Program).Assembly;
        var contentTypeProvider = new FileExtensionContentTypeProvider();

        app.MapGet($"{dashboardPath}/favicon.png", () => ServeDashboardFile("favicon.png"));
        app.MapGet($"{dashboardPath}/assets/{{**path}}", (string path) => ServeDashboardFile($"assets/{path}"));
        app.MapGet($"{dashboardPath}/{{**_}}", (string? _) => ServeDashboardFile("index.html"));

        return;

        IResult ServeDashboardFile(string path)
        {
            path = path.TrimStart('/', '\\');
            var resourcePath = path.Replace('/', '\\');
            var physicalPath = Path.Combine(
                AppContext.BaseDirectory,
                "Assets",
                "dashboard",
                path.Replace('/', Path.DirectorySeparatorChar));
            var stream = assembly.GetManifestResourceStream(resourcePrefix + resourcePath)
                         ?? assembly.GetManifestResourceStream(resourcePrefix + path.Replace('\\', '/'));
            if (stream is null)
            {
                if (!File.Exists(physicalPath)) return Results.NotFound();
                if (!contentTypeProvider.TryGetContentType(path, out var physicalContentType))
                    physicalContentType = "application/octet-stream";
                return Results.File(physicalPath, physicalContentType, enableRangeProcessing: true);
            }

            if (!contentTypeProvider.TryGetContentType(path, out var contentType))
                contentType = "application/octet-stream";

            return Results.File(stream, contentType, enableRangeProcessing: true);
        }
    }

    /// <summary>
    ///     Without this an endpoint that throws answers with an empty 500 and, since the nested host has no
    ///     logging providers, leaves no trace: the dashboard can then only say that something failed.
    ///     The reason goes to the host log, and to the caller when it holds the API key.
    /// </summary>
    private static async Task ReportUnhandledErrorAsync(HttpContext context, RequestDelegate next, ApiHostConfig config)
    {
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client went away; there is nobody to answer.
        }
        catch (Exception ex)
        {
            // The query string may carry the API key, so only the path is logged.
            BotLog.Error($"API 请求处理失败: {context.Request.Method} {context.Request.Path} - {ex}");
            if (context.Response.HasStarted) throw;

            var reason = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
            var message = ApiAuthentication.IsAuthorized(context, config)
                ? $"宿主处理请求时出错: {reason}"
                : "宿主处理请求时出错，详情见宿主运行日志。";
            context.Response.Clear();
            await Results.Json(new ApiError("internal_error", message),
                    statusCode: StatusCodes.Status500InternalServerError)
                .ExecuteAsync(context).ConfigureAwait(false);
        }
    }

    private static IEnumerable<string> GetListenUrls(ApiHostConfig config)
    {
        // An address written by hand that the server cannot bind would stop the whole host; skip it and say so.
        var urls = new List<string>();
        foreach (var url in config.ListenUrls.Select(value => value.Trim()).Where(value => value.Length > 0))
            if (CoreConfigService.IsListenUrl(url))
                urls.Add(url);
            else
                ShiroBot.Terminal.ConsoleOutput.Warning($"已跳过无效的 API 监听地址「{url}」，请在 config.toml 的 [api] listen_urls 中修正。");
        return urls.Count > 0 ? urls : [ApiHostConfig.DefaultListenUrl];
    }
}
