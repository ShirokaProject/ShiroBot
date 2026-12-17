using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using ShiroBot.Adapters;
using ShiroBot.Components.Reloading;
using ShiroBot.Components.Updates;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Update;

namespace ShiroBot.Hosting.Http;

internal sealed class ComponentEndpoints(
    IOptions<ApiHostConfig> options,
    HostRuntimeState runtimeState,
    AdapterManager adapterManager,
    ComponentReloadCoordinator reloadCoordinator,
    AdapterPackageManager adapterPackages) : IHostApiEndpoints
{
    public void Map(RouteGroupBuilder api)
    {
        DashboardPages.Map(api, options.Value, "/adapters", adapterManager.GetDashboardOwner);
        MapRuntime(api);
        MapCatalog(api);
        MapInstances(api);
        MapPackages(api);
    }

    private void MapRuntime(RouteGroupBuilder api)
    {
        api.MapGet("/adapter", () => Results.Ok(adapterManager.CreateStatus()));
        api.MapPost("/adapter/reload", async (HttpContext context) =>
        {
            string? assemblyPath = null;
            if (context.Request.ContentLength is > 0)
            {
                using var document = await JsonDocument
                    .ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted)
                    .ConfigureAwait(false);
                if (document.RootElement.TryGetProperty("assembly_path", out var pathElement))
                    assemblyPath = pathElement.GetString();
            }

            try
            {
                await reloadCoordinator.ReloadAdapterAsync(assemblyPath).ConfigureAwait(false);
                return Results.Ok(new { ok = true, adapter = adapterManager.CreateStatus() });
            }
            catch (Exception ex)
            {
                runtimeState.RecordEvent("Adapter reload failed: " + ex.Message, "error");
                return Results.Conflict(new { ok = false, error = "adapter_reload_failed", message = ex.Message });
            }
        });

        api.MapPost("/adapter/stop", async () =>
        {
            try
            {
                await reloadCoordinator.ExecuteAdapterMutationAsync(() => adapterManager.StopAsync())
                    .ConfigureAwait(false);
                return Results.Ok(new { ok = true, adapter = adapterManager.CreateStatus() });
            }
            catch (Exception ex)
            {
                return Results.Conflict(new { ok = false, error = "adapter_stop_failed", message = ex.Message });
            }
        });
    }

    private void MapCatalog(RouteGroupBuilder api)
    {
        api.MapGet("/adapter-packages", () => Results.Ok(adapterPackages.List().Select(package => new
        {
            id = package.Id, name = package.Name, version = package.Version, platform = package.Platform,
            models = AdapterModels.Of(package.AssemblyPath), description = package.Description,
            assembly_path = package.AssemblyPath, enabled = adapterPackages.IsPackageEnabled(package)
        })));

        api.MapGet("/adapters", () =>
        {
            var snapshots = adapterManager.GetSnapshot();
            var instances = adapterPackages.ListInstances();
            return Results.Ok(instances.Select(instance =>
            {
                var package = adapterPackages.Get(instance.PackageId)!;
                var snapshot = snapshots.FirstOrDefault(item =>
                    string.Equals(item.Id, instance.Id, StringComparison.OrdinalIgnoreCase));
                return new
                {
                    id = instance.Id, package_id = package.Id, name = instance.Name,
                    version = snapshot?.Version ?? package.Version,
                    platform = snapshot?.Platform ?? package.Platform,
                    models = AdapterModels.Of(package.AssemblyPath),
                    description = package.Description, assembly_path = (string?)instance.AssemblyPath,
                    config_path = (string?)instance.ConfigPath, enabled = instance.Enabled,
                    loaded = snapshot?.Loaded ?? false, error = snapshot?.Error,
                    restartRequired = snapshot?.RestartRequired ?? false
                };
            }).Concat(snapshots
                .Where(item =>
                    !instances.Any(instance =>
                        string.Equals(instance.Id, item.Id, StringComparison.OrdinalIgnoreCase)))
                .Select(item => new
                {
                    id = item.Id, package_id = item.Id, name = item.Name, version = item.Version ?? string.Empty,
                    platform = item.Platform,
                    models = AdapterModels.Of(item.AssemblyPath),
                    description = item.Description, assembly_path = item.AssemblyPath, config_path = (string?)null,
                    enabled = false, loaded = item.Loaded, error = item.Error,
                    restartRequired = item.RestartRequired
                })));
        });
    }

    private void MapInstances(RouteGroupBuilder api)
    {
        api.MapPost("/adapters/{packageId}/instances",
            async (string packageId, AdapterInstanceCreateRequest request) =>
            {
                try
                {
                    var instance = await reloadCoordinator.ExecuteAdapterMutationAsync(() =>
                        adapterManager.CreateInstanceAsync(adapterPackages, packageId, request.Id, request.Name))
                        .ConfigureAwait(false);
                    return Results.Ok(new
                        { ok = true, adapter = new { id = instance.Id }, message = "实例已创建，请配置后启动。" });
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException
                                               or UnauthorizedAccessException)
                {
                    return Results.Conflict(new
                        { ok = false, error = "instance_create_failed", message = ex.Message });
                }
            });

        api.MapPost("/adapters/{id}/start", async (string id) =>
        {
            try
            {
                var instance = adapterPackages.GetInstance(id);
                if (instance is null)
                    return Results.NotFound(new
                    {
                        ok = false, error = "adapter_not_found", message = $"未找到适配器: {id}", restartRequired = false
                    });
                await reloadCoordinator.ExecuteAdapterMutationAsync(async () =>
                {
                    await adapterManager.LoadInstanceAsync(instance).ConfigureAwait(false);
                    adapterPackages.SetInstanceEnabled(instance.Id, true);
                    // Instances carry the switch now; a package that was turned off is turned back on for
                    // this one only, so its other instances, which were not running, stay off.
                    if (!instance.PackageEnabled) adapterPackages.EnablePackageForInstance(instance);
                }).ConfigureAwait(false);
                return Results.Ok(new { ok = true, restartRequired = false });
            }
            catch (Exception ex)
            {
                return AdapterOperationError("adapter_start_failed", ex);
            }
        });
        api.MapPost("/adapters/{id}/stop", async (string id) =>
        {
            try
            {
                await reloadCoordinator.ExecuteAdapterMutationAsync(async () =>
                {
                    await adapterManager.StopByIdAsync(id).ConfigureAwait(false);
                    adapterPackages.SetInstanceEnabled(id, false);
                }).ConfigureAwait(false);
                return Results.Ok(new { ok = true, restartRequired = false });
            }
            catch (Exception ex)
            {
                return AdapterOperationError("adapter_stop_failed", ex);
            }
        });
        api.MapPost("/adapters/{id}/reload", async (string id) =>
        {
            try
            {
                await reloadCoordinator.ReloadAdapterByIdAsync(id).ConfigureAwait(false);
                return Results.Ok(new { ok = true, restartRequired = false });
            }
            catch (Exception ex)
            {
                return AdapterOperationError("adapter_reload_failed", ex);
            }
        });
        // Edit an instance's ID / display name. Both are handed to the adapter at load, so a running instance restarts.
        api.MapPatch("/adapters/{id}", async (string id, AdapterInstanceUpdateRequest request) =>
        {
            try
            {
                var instance = adapterPackages.GetInstance(id);
                if (instance is null)
                    return Results.NotFound(new
                    {
                        ok = false, error = "adapter_not_found", message = $"未找到适配器: {id}", restartRequired = false
                    });
                var newId = string.IsNullOrWhiteSpace(request.Id) ? instance.Id : request.Id.Trim();
                var renamed = !string.Equals(newId, instance.Id, StringComparison.OrdinalIgnoreCase);
                InstalledAdapterInstance? updated = null;
                string? startError = null;
                await reloadCoordinator.ExecuteAdapterMutationAsync(async () =>
                {
                    var wasLoaded =
                        adapterManager.LoadedIds.Contains(instance.Id, StringComparer.OrdinalIgnoreCase);
                    if (wasLoaded) await adapterManager.StopByIdAsync(instance.Id).ConfigureAwait(false);
                    try
                    {
                        updated = adapterPackages.UpdateInstance(instance.Id, newId, request.Name);
                    }
                    catch
                    {
                        if (wasLoaded) await adapterManager.LoadInstanceAsync(instance).ConfigureAwait(false);
                        throw;
                    }

                    if (renamed) adapterManager.ForgetRemovedAdapter(instance.Id);
                    // The edit is saved either way; a failed restart shows on the instance like any start error.
                    if (wasLoaded)
                        try
                        {
                            await adapterManager.LoadInstanceAsync(updated).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            startError = ex.Message;
                        }
                }).ConfigureAwait(false);
                return Results.Ok(new
                {
                    ok = startError is null, restartRequired = false,
                    adapter = new { id = updated!.Id, name = updated.Name },
                    message = startError is null ? "实例已保存。" : $"实例已保存，但重新启动失败：{startError}"
                });
            }
            catch (InvalidOperationException ex) when (ex is not ComponentUnloadPendingException)
            {
                return Results.Conflict(new
                {
                    ok = false, error = "instance_update_failed", message = ex.Message, restartRequired = false
                });
            }
            catch (Exception ex)
            {
                return AdapterOperationError("instance_update_failed", ex);
            }
        });
        api.MapDelete("/adapters/{id}", async (string id) =>
        {
            try
            {
                var restartRequired = adapterManager.GetSnapshot().Any(item =>
                    string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase) && item.RestartRequired);
                await reloadCoordinator.ExecuteAdapterMutationAsync(async () =>
                {
                    if (adapterManager.LoadedIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                        try
                        {
                            await adapterManager.StopByIdAsync(id, true).ConfigureAwait(false);
                        }
                        catch (ComponentUnloadPendingException)
                        {
                            restartRequired = true;
                        }

                    adapterPackages.DeleteInstance(id);
                    adapterManager.ForgetRemovedAdapter(id);
                }).ConfigureAwait(false);
                return Results.Ok(new
                {
                    ok = true,
                    restartRequired,
                    message = restartRequired ? "实例已删除，重启宿主后将释放残留程序集。" : "实例已删除，适配器包继续保留。"
                });
            }
            catch (Exception ex)
            {
                return AdapterOperationError("adapter_delete_failed", ex);
            }
        });
    }

    private void MapPackages(RouteGroupBuilder api)
    {
        // Package master switch: off stops every instance but keeps their own switches; on starts the ones that are on.
        api.MapPost("/adapter-packages/{id}/start", async (string id) =>
        {
            try
            {
                if (adapterPackages.Get(id) is null)
                    return Results.NotFound(new
                    {
                        ok = false, error = "adapter_not_found", message = $"未找到适配器: {id}", restartRequired = false
                    });
                var failed = new List<string>();
                await reloadCoordinator.ExecuteAdapterMutationAsync(async () =>
                {
                    adapterPackages.SetPackageEnabled(id, true);
                    foreach (var instance in adapterPackages.ListInstances().Where(item =>
                                 string.Equals(item.PackageId, id, StringComparison.OrdinalIgnoreCase) &&
                                 item.Enabled))
                        try
                        {
                            await adapterManager.LoadInstanceAsync(instance).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            failed.Add($"{instance.Id}: {ex.Message}");
                        }
                }).ConfigureAwait(false);
                return Results.Ok(new
                {
                    ok = true, restartRequired = false,
                    message = failed.Count == 0 ? "适配器已打开。" : "适配器已打开，部分实例启动失败：" + string.Join("；", failed)
                });
            }
            catch (Exception ex)
            {
                return AdapterOperationError("adapter_start_failed", ex);
            }
        });
        api.MapPost("/adapter-packages/{id}/stop", async (string id) =>
        {
            try
            {
                if (adapterPackages.Get(id) is null)
                    return Results.NotFound(new
                    {
                        ok = false, error = "adapter_not_found", message = $"未找到适配器: {id}", restartRequired = false
                    });
                var restartRequired = false;
                await reloadCoordinator.ExecuteAdapterMutationAsync(async () =>
                {
                    adapterPackages.SetPackageEnabled(id, false);
                    foreach (var instance in adapterPackages.ListInstances().Where(item =>
                                 string.Equals(item.PackageId, id, StringComparison.OrdinalIgnoreCase)))
                        try
                        {
                            await adapterManager.StopByIdAsync(instance.Id).ConfigureAwait(false);
                        }
                        catch (ComponentUnloadPendingException)
                        {
                            restartRequired = true;
                        }
                }).ConfigureAwait(false);
                return Results.Ok(new
                    { ok = true, restartRequired, message = restartRequired ? "适配器已关闭，重启宿主后释放残留程序集。" : "适配器已关闭。" });
            }
            catch (Exception ex)
            {
                return AdapterOperationError("adapter_stop_failed", ex);
            }
        });
        api.MapPost("/adapter-packages/{id}/reload", async (string id) =>
        {
            try
            {
                if (adapterPackages.Get(id) is null)
                    return Results.NotFound(new
                    {
                        ok = false, error = "adapter_not_found", message = $"未找到适配器: {id}", restartRequired = false
                    });
                var reloaded = 0;
                await reloadCoordinator.ExecuteAdapterMutationAsync(async () =>
                {
                    foreach (var instance in adapterPackages.ListInstances().Where(item =>
                                 string.Equals(item.PackageId, id, StringComparison.OrdinalIgnoreCase) &&
                                 adapterManager.LoadedIds.Contains(item.Id, StringComparer.OrdinalIgnoreCase)))
                    {
                        await adapterManager.ReloadByIdAsync(instance.Id).ConfigureAwait(false);
                        reloaded++;
                    }
                }).ConfigureAwait(false);
                return Results.Ok(new
                {
                    ok = true, restartRequired = false,
                    message = reloaded == 0 ? "没有运行中的实例需要重载。" : $"已重载 {reloaded} 个实例。"
                });
            }
            catch (Exception ex)
            {
                return AdapterOperationError("adapter_reload_failed", ex);
            }
        });
        api.MapDelete("/adapter-packages/{id}", async (string id) =>
        {
            try
            {
                // A package whose files are damaged or half removed is no longer listed, but must stay removable.
                if (adapterPackages.Get(id) is null && !adapterPackages.HasPackageFiles(id))
                    return adapterPackages.HasStagedDeletion(id)
                        ? Results.Ok(new
                        {
                            ok = true, restartRequired = true, pendingDelete = true,
                            message = "适配器包已登记删除，重启宿主后完成清理。"
                        })
                        : Results.NotFound(new { error = "adapter_not_found", message = $"未找到适配器包: {id}" });
                var restartRequired = false;
                var removed = true;
                await reloadCoordinator.ExecuteAdapterMutationAsync(async () =>
                {
                    foreach (var instance in adapterPackages.ListInstances().Where(item =>
                                 string.Equals(item.PackageId, id, StringComparison.OrdinalIgnoreCase)))
                    {
                        restartRequired |= adapterManager.GetSnapshot().Any(item =>
                            string.Equals(item.Id, instance.Id, StringComparison.OrdinalIgnoreCase) &&
                            item.RestartRequired);
                        if (adapterManager.LoadedIds.Contains(instance.Id, StringComparer.OrdinalIgnoreCase))
                            try
                            {
                                // Deleting must not depend on the adapter stopping cleanly.
                                await adapterManager.StopByIdAsync(instance.Id, true).ConfigureAwait(false);
                            }
                            catch (ComponentUnloadPendingException)
                            {
                                restartRequired = true;
                            }

                        adapterManager.ForgetRemovedAdapter(instance.Id);
                    }

                    removed = adapterPackages.Uninstall(id);
                }).ConfigureAwait(false);
                if (!removed)
                {
                    runtimeState.RecommendRestart("adapter-delete:" + id,
                        $"适配器 {id} 的文件仍被占用，需要重启宿主完成删除。");
                    return Results.Ok(new
                    {
                        ok = true, restartRequired = true, pendingDelete = true,
                        message = "适配器包及实例已卸载，部分文件仍被占用，重启宿主后完成清理。"
                    });
                }

                return Results.Ok(new
                {
                    ok = true, restartRequired, message = restartRequired ? "适配器包及实例已删除，重启后释放残留程序集。" : "适配器包及实例已删除。"
                });
            }
            catch (Exception ex)
            {
                return AdapterOperationError("adapter_delete_failed", ex);
            }
        });
    }

    private static IResult AdapterOperationError(string error, Exception exception)
    {
        var restartRequired = exception is ComponentUnloadPendingException ||
                              exception.Message.Contains("需要重启", StringComparison.OrdinalIgnoreCase);
        return Results.Conflict(new { ok = false, error, message = exception.Message, restartRequired });
    }

    // Constructed by configuration/JSON deserialization.
    // ReSharper disable once ClassNeverInstantiated.Local
    private sealed record AdapterInstanceCreateRequest(string Id, string? Name = null);

    // Constructed by configuration/JSON deserialization.
    // ReSharper disable once ClassNeverInstantiated.Local
    private sealed record AdapterInstanceUpdateRequest(string? Id = null, string? Name = null);
}
