using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using ShiroBot.Hosting.Migration;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Hosting.Startup;
using ShiroBot.Plugins;
using ShiroBot.Update;
using static ShiroBot.Hosting.Http.PackageUploads;

namespace ShiroBot.Hosting.Http;

internal sealed class DataMigrationEndpoints(
    HostConfiguration hostConfig,
    PluginManager pluginManager,
    HostRuntimeState runtimeState,
    HostPowerControl powerControl) : IHostApiEndpoints
{
    private const string UploadArchiveFileName = "bundle.zip";
    private const string UploadMetaFileName = "upload.json";
    private static readonly SemaphoreSlim ImportLock = new(1, 1);

    public void Map(RouteGroupBuilder api)
    {
        api.MapGet("/system/data/summary", GetSummary);
        api.MapGet("/system/data/host/{runtime}", DownloadHostAsync);
        api.MapGet("/system/data/export", ExportAsync);
        api.MapPost("/system/data/export", ExportAsync);
        api.MapPost("/system/data/import/upload", UploadPreviewAsync);
        api.MapPost("/system/data/import/{uploadId}/confirm", ConfirmImportAsync);
        api.MapDelete("/system/data/import/pending", DiscardPending);
        api.MapDelete("/system/data/import/{uploadId}", DiscardUpload);
    }

    private DataMigrationPaths ResolvePaths()
    {
        var pluginRoot = string.IsNullOrWhiteSpace(pluginManager.PluginRootPath)
            ? Path.Combine(hostConfig.Root, "plugins")
            : pluginManager.PluginRootPath;
        return DataMigrationPaths.Resolve(
            hostConfig.Root,
            hostConfig.Manager.CoreConfigPath,
            hostConfig.AdapterDirectory,
            pluginRoot);
    }

    private IResult GetSummary()
    {
        var summary = DataMigrationService.GetSummary(ResolvePaths());
        return Results.Ok(new
        {
            config = new
            {
                exists = summary.HasConfig,
                bytes = summary.ConfigBytes
            },
            adapters = new
            {
                files = summary.AdapterFiles,
                bytes = summary.AdapterBytes,
                items = summary.Adapters
            },
            plugins = new
            {
                files = summary.PluginFiles,
                bytes = summary.PluginBytes,
                items = summary.Plugins
            },
            host_version = HostSelfUpdater.CurrentVersion,
            entries = summary.Files,
            total_files = summary.TotalFiles,
            total_bytes = summary.TotalBytes,
            pending_import = summary.PendingImport
        });
    }

    private static async Task<IResult> DownloadHostAsync(string runtime, HttpContext context, CancellationToken token)
    {
        if (runtime is not ("win-x64" or "win-arm64" or "osx-x64" or "osx-arm64" or
            "linux-x64" or "linux-arm64" or "linux-musl-x64" or "linux-musl-arm64"))
            return Results.BadRequest(new { error = "invalid_runtime", message = "不支持的目标平台。" });

        var path = Path.GetTempFileName();
        try
        {
            await Updater.DownloadMigrationHostAsync(runtime, path, token);
            context.Response.Headers.CacheControl = "no-store";
            return Results.File(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose), "application/zip");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException)
        {
            TryDeleteFile(path);
            return Results.Json(new { error = "host_download_failed", message = ex is InvalidOperationException
                ? ex.Message : "下载宿主失败，请检查 GitHub 连接或 API 限额。" }, statusCode: 502);
        }
        catch
        {
            TryDeleteFile(path);
            throw;
        }
    }

    private async Task<IResult> ExportAsync(HttpContext context, CancellationToken token)
    {
        var includeConfig = ParseBoolQuery(context.Request.Query, "config", true);
        var includeAdapters = ParseBoolQuery(context.Request.Query, "adapters", true);
        var includePlugins = ParseBoolQuery(context.Request.Query, "plugins", true);
        if (!includeConfig && !includeAdapters && !includePlugins)
            return Results.BadRequest(new
                { error = "invalid_request", message = "至少需要选择一项要导出的数据（config、adapters 或 plugins）。" });

        var exportDir = Path.Combine(Path.GetTempPath(), "ShiroBot", "data_exports");
        Directory.CreateDirectory(exportDir);
        var downloadName = DataMigrationService.CreateDefaultArchiveFileName();
        var tempArchivePath = Path.Combine(exportDir, $"{Guid.NewGuid():N}.zip");
        var paths = ResolvePaths();
        HashSet<string>? selected = null;
        if (HttpMethods.IsPost(context.Request.Method))
        {
            try
            {
                selected = await JsonSerializer.DeserializeAsync<HashSet<string>>(context.Request.Body, cancellationToken: token);
                if (selected is null || selected.Contains(null!)) throw new JsonException();
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "invalid_selection", message = "文件列表无效。" });
            }
        }
        var options = new DataExportOptions(includeConfig, includeAdapters, includePlugins, selected);

        try
        {
            await Task.Run(
                () => DataMigrationService.ExportToFile(paths, tempArchivePath, options, token),
                token).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            TryDeleteFile(tempArchivePath);
            return Results.BadRequest(new { error = "export_failed", message = ex.Message });
        }
        catch
        {
            TryDeleteFile(tempArchivePath);
            throw;
        }

        try
        {
            context.Response.Headers.CacheControl = "no-store";
            var stream = new FileStream(tempArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            return Results.File(stream, "application/zip", fileDownloadName: downloadName);
        }
        catch
        {
            TryDeleteFile(tempArchivePath);
            throw;
        }
    }

    private async Task<IResult> UploadPreviewAsync(HttpContext context, CancellationToken token)
    {
        if (context.Request.ContentLength is > DataMigrationService.MaxArchiveBytes)
            return Results.Json(
                new { error = "file_too_large", message = $"迁移压缩包不能超过 {DataMigrationService.MaxArchiveBytes / (1024 * 1024)} MiB。" },
                statusCode: StatusCodes.Status413PayloadTooLarge);

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = DataMigrationService.MaxArchiveBytes;

        var uploadId = Guid.NewGuid().ToString("N");
        var uploadRoot = GetDataImportUploadRoot(uploadId);
        Directory.CreateDirectory(uploadRoot);
        var archivePath = Path.Combine(uploadRoot, UploadArchiveFileName);
        string originalFileName;
        long archiveSize;

        try
        {
            if (context.Request.HasFormContentType)
            {
                context.Features.Set<IFormFeature>(new FormFeature(context.Request, new FormOptions
                {
                    MultipartBodyLengthLimit = DataMigrationService.MaxArchiveBytes
                }));
                var form = await context.Request.ReadFormAsync(token).ConfigureAwait(false);
                var file = form.Files.GetFile("file") ?? (form.Files is [var firstFile, ..] ? firstFile : null);
                if (file is null || file.Length == 0)
                {
                    TryDeleteDirectory(uploadRoot);
                    return Results.BadRequest(new { error = "missing_file", message = "未收到迁移压缩包文件。" });
                }

                if (file.Length > DataMigrationService.MaxArchiveBytes)
                {
                    TryDeleteDirectory(uploadRoot);
                    return Results.Json(
                        new { error = "file_too_large", message = $"迁移压缩包不能超过 {DataMigrationService.MaxArchiveBytes / (1024 * 1024)} MiB。" },
                        statusCode: StatusCodes.Status413PayloadTooLarge);
                }

                originalFileName = Path.GetFileName(file.FileName);
                if (!Path.GetExtension(originalFileName).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectory(uploadRoot);
                    return Results.BadRequest(new { error = "unsupported_file", message = "仅支持上传 .zip 格式的迁移压缩包。" });
                }

                await using var target = File.Create(archivePath);
                await file.CopyToAsync(target, token).ConfigureAwait(false);
                archiveSize = file.Length;
            }
            else if (context.Request.ContentType is { } contentType &&
                     (contentType.StartsWith("application/zip", StringComparison.OrdinalIgnoreCase) ||
                      contentType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase)))
            {
                originalFileName = "shirobot-backup.zip";
                archiveSize = await CopyBoundedAsync(context.Request.Body, archivePath,
                    DataMigrationService.MaxArchiveBytes, token).ConfigureAwait(false);
                if (archiveSize == 0)
                {
                    TryDeleteDirectory(uploadRoot);
                    return Results.BadRequest(new { error = "missing_file", message = "未收到迁移压缩包内容。" });
                }
            }
            else
            {
                TryDeleteDirectory(uploadRoot);
                return Results.BadRequest(new
                    { error = "invalid_request", message = "请使用 multipart/form-data 或 application/zip 上传迁移压缩包。" });
            }

            var inspection = await Task.Run(() => DataMigrationService.InspectArchive(archivePath),
                token).ConfigureAwait(false);

            await File.WriteAllTextAsync(
                Path.Combine(uploadRoot, UploadMetaFileName),
                JsonSerializer.Serialize(new UploadMetadata(originalFileName)),
                token).ConfigureAwait(false);

            ScheduleCleanup(uploadRoot);

            return Results.Ok(new
            {
                upload_id = uploadId,
                status = "parsed",
                file_name = originalFileName,
                size = archiveSize,
                manifest = inspection.Manifest is null
                    ? null
                    : new
                    {
                        format_version = inspection.Manifest.FormatVersion,
                        host_version = inspection.Manifest.HostVersion,
                        exported_at = inspection.Manifest.ExportedAt
                    },
                contents = new
                {
                    entries = inspection.Files,
                    partial = inspection.Manifest?.Partial == true,
                    has_config = inspection.HasConfig,
                    has_adapters = inspection.HasAdapters,
                    has_plugins = inspection.HasPlugins,
                    config_files = inspection.ConfigFiles,
                    adapter_files = inspection.AdapterFiles,
                    plugin_files = inspection.PluginFiles,
                    total_files = inspection.TotalFiles,
                    total_bytes = inspection.TotalBytes,
                    adapters = inspection.Adapters,
                    plugins = inspection.Plugins
                },
                warnings = inspection.Warnings
            });
        }
        catch (PayloadTooLargeException)
        {
            TryDeleteDirectory(uploadRoot);
            return Results.Json(
                new { error = "file_too_large", message = $"迁移压缩包不能超过 {DataMigrationService.MaxArchiveBytes / (1024 * 1024)} MiB。" },
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }
        catch (InvalidOperationException ex)
        {
            TryDeleteDirectory(uploadRoot);
            return Results.BadRequest(new { error = "invalid_archive", message = ex.Message });
        }
        catch
        {
            TryDeleteDirectory(uploadRoot);
            throw;
        }
    }

    private async Task<IResult> ConfirmImportAsync(string uploadId, HttpContext context)
    {
        DataImportConfirmRequest request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<DataImportConfirmRequest>(
                          context.Request.Body,
                          JsonSerializerOptions.Web,
                          context.RequestAborted).ConfigureAwait(false)
                      ?? new DataImportConfirmRequest();
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "invalid_json", message = "确认导入请求不是有效 JSON。" });
        }

        if (!DataMigrationService.TryParseImportMode(request.Mode, out var mode))
            return Results.BadRequest(new { error = "invalid_mode", message = "mode 必须是 replace 或 merge。" });

        string uploadRoot;
        try
        {
            uploadRoot = GetDataImportUploadRoot(uploadId);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { error = "invalid_upload_id", message = ex.Message });
        }

        var archivePath = Path.Combine(uploadRoot, UploadArchiveFileName);
        if (!File.Exists(archivePath))
            return Results.NotFound(new { error = "upload_not_found", message = "上传记录不存在或已过期，请重新上传。" });

        await ImportLock.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        try
        {
            if (!File.Exists(archivePath))
                return Results.NotFound(new { error = "upload_not_found", message = "上传记录不存在或已过期，请重新上传。" });

            var sourceFileName = ReadUploadFileName(uploadRoot);
            var paths = ResolvePaths();
            var options = new DataImportOptions(mode, request.PreserveApiConfig, request.Selected);

            var pending = await Task.Run(
                () => DataMigrationService.StageImportFromArchive(paths, archivePath, options, sourceFileName,
                    context.RequestAborted),
                context.RequestAborted).ConfigureAwait(false);

            TryDeleteDirectory(uploadRoot);
            runtimeState.RecommendRestart("data-import",
                $"数据迁移包已暂存（模式: {DataMigrationService.FormatMode(mode)}，共 {pending.TotalFiles} 个文件），重启宿主后生效。");

            if (request.Restart)
            {
                var restart = powerControl.Restart();
                return Results.Ok(new
                {
                    ok = true,
                    staged = true,
                    restarting = restart.Ok,
                    mode = pending.Mode,
                    preserve_api_config = pending.PreserveApiConfig,
                    pending,
                    message = restart.Ok
                        ? $"数据迁移包已暂存。{restart.Message}"
                        : $"数据迁移包已暂存，但未能立即重启：{restart.Message}"
                });
            }

            return Results.Ok(new
            {
                ok = true,
                staged = true,
                restarting = false,
                mode = pending.Mode,
                preserve_api_config = pending.PreserveApiConfig,
                pending,
                message = "数据迁移包已暂存，下次重启宿主时将自动应用。"
            });
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { error = "import_failed", message = ex.Message });
        }
        finally
        {
            ImportLock.Release();
        }
    }

    private IResult DiscardPending()
    {
        var discarded = DataMigrationService.DiscardPendingImport(ResolvePaths());
        if (discarded) runtimeState.ClearRestartRecommendation("data-import");
        return Results.Ok(new
        {
            ok = true,
            discarded,
            message = discarded ? "已取消暂存的数据迁移任务。" : "当前没有待应用的数据迁移任务。"
        });
    }

    private static IResult DiscardUpload(string uploadId)
    {
        try
        {
            TryDeleteDirectory(GetDataImportUploadRoot(uploadId));
            return Results.Ok(new { ok = true });
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { error = "invalid_upload_id", message = ex.Message });
        }
    }

    private static bool ParseBoolQuery(IQueryCollection query, string key, bool defaultValue)
    {
        if (!query.TryGetValue(key, out var raw)) return defaultValue;
        var text = raw.ToString().Trim();
        if (text.Length == 0) return defaultValue;
        if (text is "1" or "true" or "True" or "TRUE" or "yes" or "on") return true;
        if (text is "0" or "false" or "False" or "FALSE" or "no" or "off") return false;
        return defaultValue;
    }

    private static string? ReadUploadFileName(string uploadRoot)
    {
        var path = Path.Combine(uploadRoot, UploadMetaFileName);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<UploadMetadata>(File.ReadAllText(path))?.FileName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static async Task<long> CopyBoundedAsync(
        Stream source,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        long total = 0;
        var buffer = new byte[81920];
        await using var target = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 81920, FileOptions.Asynchronous);
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes) throw new PayloadTooLargeException();
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return total;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record UploadMetadata(string FileName);

    private sealed class PayloadTooLargeException : Exception;

    private sealed record DataImportConfirmRequest(
        [property: JsonPropertyName("mode")] string? Mode = null,
        [property: JsonPropertyName("preserve_api_config")] bool PreserveApiConfig = false,
        [property: JsonPropertyName("restart")] bool Restart = true,
        [property: JsonPropertyName("selected")] HashSet<string>? Selected = null);
}
