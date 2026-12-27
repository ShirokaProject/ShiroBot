using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ShiroBot.Adapters;
using ShiroBot.Components.Reloading;
using ShiroBot.Components.Updates;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Update;
using static ShiroBot.Hosting.Http.PackageUploads;

namespace ShiroBot.Hosting.Http;

internal sealed class AdapterInstallEndpoints(
    HostRuntimeState runtimeState,
    AdapterManager adapterManager,
    ComponentReloadCoordinator reloadCoordinator,
    AdapterMarketplaceCache adapterMarket,
    AdapterPackageManager adapterPackages) : IHostApiEndpoints
{
    public void Map(RouteGroupBuilder api)
    {
        api.MapGet("/adapter-market/adapters", MarketAsync);
        api.MapPost("/adapters/upload", PreviewUploadAsync);
        api.MapPost("/adapters/upload/{uploadId}/confirm", ConfirmAsync);
        api.MapDelete("/adapters/upload/{uploadId}", Discard);
        api.MapPost("/adapters/install/github", PreviewGitHubAsync);
    }

    private async Task<IResult> MarketAsync(HttpRequest http, CancellationToken token)
    {
        http.HttpContext.Response.Headers.CacheControl = "no-store";
        var installed = adapterPackages.List();
        var loaded = adapterManager.LoadedIds;
        var forceRefresh = http.Query.TryGetValue("refresh", out var refreshValue) &&
                           (refreshValue == "1" || string.Equals(refreshValue, "true", StringComparison.OrdinalIgnoreCase));
        JsonObject catalog;
        try
        {
            catalog = await adapterMarket.GetCatalogAsync(token, forceRefresh).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { error = "marketplace_unavailable", message = ex.Message },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var entries = catalog["adapters"]!.AsArray();
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || entry["id"]?.GetValue<string>() is not { } id) continue;
            var package = installed.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
            if (package is null) continue;
            entry["installed"] = new JsonObject
            {
                ["version"] = package.Version,
                ["enabled"] = adapterPackages.ListInstances()
                    .Any(item => item.PackageId == package.Id && item.Enabled),
                ["loaded"] = adapterPackages.ListInstances().Any(item =>
                    item.PackageId == package.Id && loaded.Contains(item.Id, StringComparer.OrdinalIgnoreCase))
            };
        }

        return Results.Ok(new { adapters = entries, generatedAt = catalog["generatedAt"] ?? catalog["generated_at"] });
    }

    private async Task<IResult> PreviewUploadAsync(HttpRequest http, CancellationToken token)
    {
        if (!http.HasFormContentType)
            return Results.BadRequest(new
                { error = "invalid_request", message = "请使用 multipart/form-data 上传 Adapter 文件。" });
        var form = await http.ReadFormAsync(token).ConfigureAwait(false);
        var file = form.Files.GetFile("file") ?? (form.Files is [var firstFile, ..] ? firstFile : null);
        if (file is null || file.Length == 0)
            return Results.BadRequest(new { error = "missing_file", message = "未收到 Adapter 文件。" });
        if (file.Length > MaxBytes)
            return Results.BadRequest(new { error = "file_too_large", message = "Adapter 文件不能超过 100MB。" });
        var uploadId = Guid.NewGuid().ToString("N");
        var root = GetAdapterUploadRoot(uploadId);
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, Path.GetFileName(file.FileName));
            await using (var stream = File.Create(path))
            {
                await file.CopyToAsync(stream, token).ConfigureAwait(false);
            }

            var probe = adapterPackages.Prepare(path, root);
            ScheduleCleanup(root);
            return Results.Ok(CreateAdapterPreview(uploadId, probe, adapterPackages.Get(probe.Id), "upload",
                Path.GetFileName(path), file.Length));
        }
        catch (InvalidOperationException ex)
        {
            TryDeleteDirectory(root);
            return Results.BadRequest(new { error = "invalid_adapter", message = ex.Message });
        }
    }

    private async Task<IResult> ConfirmAsync(string uploadId, HttpContext context)
    {
        var root = GetAdapterUploadRoot(uploadId);
        if (!Directory.Exists(root))
            return Results.NotFound(new { error = "upload_not_found", message = "上传的适配器包已过期或不存在，请重新上传。" });
        var request =
            await JsonSerializer
                .DeserializeAsync<UploadConfirmRequest>(context.Request.Body, JsonSerializerOptions.Web,
                    context.RequestAborted).ConfigureAwait(false) ?? new UploadConfirmRequest();
        try
        {
            var source = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
                             .FirstOrDefault(path => Path.GetExtension(path) is ".dll" or ".zip")
                         ?? throw new InvalidOperationException("上传文件不存在。");
            var probe = adapterPackages.Prepare(source, root);
            var existing = adapterPackages.Get(probe.Id);
            if (existing is not null && !request.Replace)
                return Results.Conflict(new { error = "adapter_exists", message = "Adapter 已存在，请确认替换。" });
            var outcome = await AdapterPackageInstaller.InstallAsync(adapterPackages, adapterManager,
                    reloadCoordinator, runtimeState, probe, request.Enable)
                .ConfigureAwait(false);
            TryDeleteDirectory(root);
            if (outcome.Result is not { Package: var installed, StartError: var startError })
                return Results.Ok(new
                {
                    ok = true,
                    adapter = new { id = probe.Id, enabled = request.Enable },
                    rollback = false,
                    restarted = false,
                    pending_restart = true,
                    reason = outcome.PendingReason,
                    message = $"当前版本无法热替换，新版本 {probe.Version} 已暂存，将在下次重启宿主时替换。无法释放程序集的实例已停止，其他运行中的实例不受影响。"
                });
            if (startError is not null)
                // Installed but left disabled: configure it, then start it from the adapter page.
                return Results.Ok(new
                {
                    ok = true,
                    adapter = new { id = installed.Id, enabled = false },
                    rollback = false,
                    restarted = false,
                    started = false,
                    start_error = startError,
                    message = $"Adapter 已安装，但启动失败，已保持停用。请先完成配置再启动：{startError}"
                });
            return Results.Ok(new
            {
                ok = true, adapter = new { id = installed.Id }, rollback = false,
                started = adapterPackages.ListInstances().Any(item =>
                    item.PackageId == installed.Id && adapterManager.LoadedIds.Contains(item.Id)),
                message = existing is null ? "适配器包已安装，请展开并添加实例。" : "适配器程序集已更新，所有实例配置已保留。"
            });
        }
        catch (Exception ex) when
            (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return Results.Conflict(new
            {
                error = "install_failed", message = ex.Message,
                rollback = ex.Message.Contains("恢复", StringComparison.Ordinal),
                restarted = ex.Message.Contains("恢复", StringComparison.Ordinal)
            });
        }
    }

    private static IResult Discard(string uploadId)
    {
        TryDeleteDirectory(GetAdapterUploadRoot(uploadId));
        return Results.Ok(new { ok = true });
    }

    private async Task<IResult> PreviewGitHubAsync(GitHubInstallRequest request, HttpContext context)
    {
        if (!TryNormalizeGitHubRepository(request.Repository, out var repository))
            return Results.BadRequest(new
                { error = "invalid_repository", message = "仓库地址无效，请填写 owner/repo 或 GitHub 仓库链接。" });
        string assetUrl;
        string assetName;
        string? digest = null;
        if (!string.IsNullOrWhiteSpace(request.AssetUrl))
        {
            if (!TryNormalizeSha256(request.AssetSha256, out digest) ||
                !TryNormalizeGitHubAssetUrl(request.AssetUrl, request.AssetName, repository, out assetUrl,
                    out assetName))
                return Results.BadRequest(new
                    { error = "invalid_asset", message = "assetUrl、assetName 或 assetSha256 无效。" });
        }
        else
        {
            var release = await Updater
                .GetLatestPluginPackageAsync(repository, request.IncludePrerelease, context.RequestAborted)
                .ConfigureAwait(false);
            if (release is null || string.IsNullOrWhiteSpace(release.AssetDownloadUrl) ||
                string.IsNullOrWhiteSpace(release.AssetName))
                return Results.NotFound(new { error = "release_not_found", message = "该仓库没有可安装的适配器 Release。" });
            assetUrl = release.AssetDownloadUrl;
            assetName = release.AssetName;
        }

        var uploadId = Guid.NewGuid().ToString("N");
        var root = GetAdapterUploadRoot(uploadId);
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, Path.GetFileName(assetName));
            await Updater.DownloadFileAsync(assetUrl, path, context.RequestAborted, MaxBytes,
                    digest)
                .ConfigureAwait(false);
            var probe = adapterPackages.Prepare(path, root);
            ScheduleCleanup(root);
            return Results.Ok(CreateAdapterPreview(uploadId, probe, adapterPackages.Get(probe.Id), "github",
                assetName, new FileInfo(path).Length, repository));
        }
        catch (InvalidOperationException ex)
        {
            TryDeleteDirectory(root);
            return Results.BadRequest(new { error = "invalid_adapter", message = ex.Message });
        }
    }

    private static object CreateAdapterPreview(
        string uploadId,
        AdapterPackageProbe probe,
        InstalledAdapterPackage? installed,
        string sourceType,
        string fileName,
        long size,
        string? repository = null)
    {
        return new
        {
            upload_id = uploadId,
            status = "parsed",
            source = new { type = sourceType, repository },
            adapter = new
            {
                id = probe.Id, name = probe.Name, version = probe.Version, platform = probe.Platform,
                description = probe.Description, entry_assembly = Path.GetFileName(probe.EntryAssemblyPath)
            },
            package = new { file_name = fileName, type = probe.Type, size },
            conflict = new
            {
                exists = installed is not null, installed_version = installed?.Version,
                uploaded_version = probe.Version, action = installed is null ? "install" : "replace"
            }
        };
    }

}
