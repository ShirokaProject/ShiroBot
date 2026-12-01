using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ShiroBot.Configuration;
using ShiroBot.Integrations.Avalonia;
using ShiroBot.SDK.Models;
using ShiroBot.Terminal;
using ShiroBot.Update;

namespace ShiroBot.Hosting.Http;

internal sealed partial class HostHttpServer
{
    private static readonly JsonSerializerOptions CoreConfigJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal sealed partial class SystemEndpoints
    {
        private void MapConfiguration(RouteGroupBuilder api)
        {
            var config = options.Value;
            var configPath = configManager.CoreConfigPath;

            api.MapGet("/config",
                async () => Results.Ok(
                    CreateConfigResponse(await configManager.LoadCoreConfig().ConfigureAwait(false))));
            api.MapPatch("/config", async (HttpContext context) =>
            {
                JsonDocument document;
                try
                {
                    document = await JsonDocument
                        .ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted)
                        .ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { ok = false, message = "配置格式不是有效 JSON", msg = "配置格式不是有效 JSON" });
                }

                using (document)
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                        return Results.BadRequest(new { ok = false, message = "配置更新内容必须是对象", msg = "配置更新内容必须是对象" });

                    try
                    {
                        if (!document.RootElement.TryGetProperty("config", out var configPatch) ||
                            configPatch.ValueKind != JsonValueKind.Object)
                            return Results.BadRequest(new
                                { ok = false, message = "请求必须包含 config 对象。", msg = "请求必须包含 config 对象。" });

                        ApplyConfigPatch(configPatch, config, configManager, configPath);
                        return Results.Ok(new
                        {
                            ok = true,
                            msg = "配置更新成功",
                            schema = GetCoreConfigSchema()
                        });
                    }
                    catch (InvalidOperationException ex)
                    {
                        return Results.BadRequest(new { ok = false, message = ex.Message, msg = ex.Message });
                    }
                }
            });
        }
    }

    private static object[] GetCoreConfigSchema()
    {
        return
        [
            .. GetComponentConfigSchema(typeof(CoreConfig).Assembly)
                .OfType<ConfigSchemaItem>()
                .Where(item => item.Key is not "protocols")
                .Select(item => item.Key == "plugin_routes"
                    ? item with
                    {
                        Fields = item.Fields?.Where(field =>
                            field.Key is "default" or "message_prefix").ToArray()
                    }
                    : item)
        ];
    }

    private static object CreateConfigResponse(CoreConfig config)
    {
        return new
        {
            schema = GetCoreConfigSchema(),
            config = JsonSerializer.SerializeToElement(config, CoreConfigJsonOptions)
        };
    }

    /// <summary>
    ///     Saves permission entries as canonical instanceId:userId, without blanks or repeats (instance IDs compare
    ///     case-insensitively, as when matching); throws for an entry that is not instanceId:userId.
    /// </summary>
    private static string[] NormalizePermissionList(IEnumerable<string> entries)
    {
        return
        [
            .. entries.Where(entry => !string.IsNullOrWhiteSpace(entry))
                .Select(ParsePermissionEntry)
                .DistinctBy(entry => (entry.InstanceId.ToUpperInvariant(), entry.UserId))
                .Select(entry => entry.ToConfigString())
        ];
    }

    private static UserReference ParsePermissionEntry(string entry)
    {
        try
        {
            return UserReference.Parse(entry);
        }
        catch (Exception error) when (error is FormatException or ArgumentException)
        {
            throw new InvalidOperationException(
                $"权限列表中的「{entry.Trim()}」格式不对：需要写成 实例ID:用户ID（如 qq:10001），不能只写账号。", error);
        }
    }

    private static void ApplyConfigPatch(
        JsonElement patch,
        ApiHostConfig currentApiConfig,
        ConfigManager configManager,
        string configPath)
    {
        if (patch.TryGetProperty("api", out var requestedApi) && requestedApi.ValueKind == JsonValueKind.Object &&
            TryGetString(requestedApi, "token", out var requestedToken) && string.IsNullOrWhiteSpace(requestedToken))
            throw new InvalidOperationException("运行中的 API 令牌不能设为空；可在控制台执行 api token 生成新令牌。");
        string? defaultRouteMode = null;
        string[]? defaultRouteGroups = null;
        string? messagePrefix = null;
        bool? saveLogs = null;
        int? logRetention = null;
        if (patch.TryGetProperty("logs", out var logsPatch))
        {
            if (logsPatch.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("logs 必须是对象。");
            if (logsPatch.TryGetProperty("save_to_file", out var savePatch))
                saveLogs = savePatch.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? savePatch.GetBoolean()
                    : throw new InvalidOperationException("logs.save_to_file 必须是布尔值。");
            if (logsPatch.TryGetProperty("retention_days", out var retentionPatch))
            {
                if (retentionPatch.ValueKind != JsonValueKind.Number || !retentionPatch.TryGetInt32(out var days) ||
                    days is < 1 or > 3650)
                    throw new InvalidOperationException("日志保留天数必须是 1–3650 的整数。");
                logRetention = days;
            }
        }

        if (patch.TryGetProperty("plugin_routes", out var routesPatch))
        {
            if (routesPatch.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("plugin_routes 必须是对象。");
            if (routesPatch.TryGetProperty("message_prefix", out var prefixPatch))
                messagePrefix = prefixPatch.ValueKind == JsonValueKind.String
                    ? prefixPatch.GetString()!
                    : throw new InvalidOperationException("plugin_routes.message_prefix 必须是字符串。");
            // require_message_prefix was removed (a non-empty prefix now means required); older dashboards may still
            // send it, so it is accepted and ignored.
            if (routesPatch.TryGetProperty("default", out var defaultPatch))
            {
                if (defaultPatch.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("plugin_routes.default 必须是对象。");
                if (TryGetString(defaultPatch, "mode", out var mode))
                {
                    defaultRouteMode = NormalizePluginRouteMode(mode);
                    if (defaultRouteMode == "default")
                        throw new InvalidOperationException("默认路由模式只能是 whitelist 或 blacklist。");
                }

                if (TryGetIdArray(defaultPatch, "groups", out var groups))
                    defaultRouteGroups =
                        [.. groups.Select(value => value.Trim()).Where(value => value.Length > 0).Distinct()];
            }
        }

        // Validated before anything is written, so a rejected value leaves the file untouched.
        var hasShowid = TryGetBool(patch, "showid", out var showid);
        var hasOwners = TryGetIdArray(patch, "owner_list", out var ownerList);
        var hasAdmins = TryGetIdArray(patch, "admin_list", out var adminList);
        if (hasOwners) ownerList = NormalizePermissionList(ownerList);
        if (hasAdmins) adminList = NormalizePermissionList(adminList);
        // Auto switches by the clock (dark 18:00–06:00); older dashboards sent "System" for it.
        var avaloniaTheme = TryGetString(patch, "avalonia_theme", out var requestedTheme)
            ? requestedTheme.Trim().ToLowerInvariant() switch
            {
                "light" => "Light",
                "dark" => "Dark",
                "auto" or "system" => "Auto",
                _ => throw new InvalidOperationException("avalonia_theme 只能是 Light、Dark 或 Auto。")
            }
            : null;

        // [update]: validated up front like the rest, written below
        string? autoUpdateTime = null;
        if (patch.TryGetProperty("update", out var updatePatch))
        {
            if (updatePatch.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("update 配置必须是对象。");
            if (TryGetString(updatePatch, "time", out var requestedUpdateTime))
                autoUpdateTime = AutoUpdateSchedule.TryParseTime(requestedUpdateTime, out var parsedUpdateTime)
                    ? parsedUpdateTime.ToString("HH:mm", CultureInfo.InvariantCulture)
                    : throw new InvalidOperationException("update.time 必须是 HH:mm 格式的时间，例如 02:00。");
        }

        // [notifications]: one switch per kind
        bool?[] notificationSwitches = [null, null, null, null];
        string[] notificationKeys = ["host_updates", "plugin_updates", "adapter_updates", "new_logins"];
        if (patch.TryGetProperty("notifications", out var notificationsPatch))
        {
            if (notificationsPatch.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("notifications 必须是对象。");
            for (var i = 0; i < notificationKeys.Length; i++)
                if (notificationsPatch.TryGetProperty(notificationKeys[i], out var value))
                    notificationSwitches[i] = value.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? value.GetBoolean()
                        : throw new InvalidOperationException($"notifications.{notificationKeys[i]} 必须是布尔值。");
        }

        // [api] wrong-key bans
        bool? banEnabled = null;
        int? banMaxFailures = null, banFindMinutes = null, banMinutes = null;
        string[]? banIgnore = null, trustedProxies = null;
        if (patch.TryGetProperty("api", out var banPatch) && banPatch.ValueKind == JsonValueKind.Object)
        {
            if (banPatch.TryGetProperty("ban_enabled", out var enabledPatch))
                banEnabled = enabledPatch.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? enabledPatch.GetBoolean()
                    : throw new InvalidOperationException("api.ban_enabled 必须是布尔值。");
            banMaxFailures = ReadRange(banPatch, "ban_max_failures", "封禁前允许错误次数", 1, 1000);
            banFindMinutes = ReadRange(banPatch, "ban_find_minutes", "统计时间", 1, 1440);
            banMinutes = ReadRange(banPatch, "ban_minutes", "封禁时长", 1, 525600);
            if (TryGetStringArray(banPatch, "ban_ignore", out var ignore))
                banIgnore = NormalizeAddressRanges(ignore, "不封禁的地址");
            if (TryGetStringArray(banPatch, "trusted_proxies", out var proxies))
                trustedProxies = NormalizeAddressRanges(proxies, "可信反向代理");
        }

        // [api] addresses: a listen address the server cannot bind stops the host from starting at all, and
        // then the Dashboard cannot reach it to undo the change, so both lists are checked before anything is saved.
        string[]? listenUrls = null;
        string[]? publicBaseUrls = null;
        if (patch.TryGetProperty("api", out var apiAddresses) && apiAddresses.ValueKind == JsonValueKind.Object)
        {
            if (TryGetStringArray(apiAddresses, "listen_urls", out var requestedListen))
                listenUrls = NormalizeUrls(requestedListen, "监听地址", true);
            if (TryGetStringArray(apiAddresses, "public_base_url", out var requestedPublic))
                publicBaseUrls = NormalizeUrls(requestedPublic, "外部基础 URL", false);
        }

        if (defaultRouteMode is not null)
            configManager.SetConfigValue(configPath, "plugin_routes.default.mode", defaultRouteMode);
        if (defaultRouteGroups is not null)
            configManager.SetConfigValue(configPath, "plugin_routes.default.groups", defaultRouteGroups);
        if (messagePrefix is not null)
        {
            configManager.SetConfigValue(configPath, "plugin_routes.message_prefix", messagePrefix);
            // Drop the retired switch so the file no longer suggests it still applies.
            configManager.RemoveConfigValue(configPath, "plugin_routes.require_message_prefix");
        }
        if (saveLogs is { } saveToFile)
            configManager.SetConfigValue(configPath, "logs.save_to_file", saveToFile);
        if (logRetention is { } retentionDays)
            configManager.SetConfigValue(configPath, "logs.retention_days", retentionDays);

        if (hasShowid) configManager.SetConfigValue(configPath, "showid", showid);

        if (TryGetStringArray(patch, "protocols", out var protocols))
            configManager.SetConfigValue(configPath, "protocols",
                protocols.Select(value => value.Trim()).Where(value => value.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray());

        if (TryGetBool(patch, "enable_log", out var enableLog))
        {
            ConsoleOutput.IsEnabled = enableLog;
            configManager.SetConfigValue(configPath, "enable_log", enableLog);
        }

        if (TryGetBool(patch, "disable_console_input", out var disableConsoleInput))
            configManager.SetConfigValue(configPath, "disable_console_input", disableConsoleInput);

        if (TryGetNullableString(patch, "github_proxy", out var githubProxy))
            configManager.SetConfigValue(configPath, "github_proxy", githubProxy ?? string.Empty);

        if (TryGetString(patch, "host_update_repository", out var hostUpdateRepository))
            configManager.SetConfigValue(configPath, "host_update_repository", hostUpdateRepository);

        if (TryGetBool(patch, "owner_notifications", out var ownerNotifications))
            configManager.SetConfigValue(configPath, "owner_notifications", ownerNotifications);

        for (var i = 0; i < notificationKeys.Length; i++)
            if (notificationSwitches[i] is { } notificationEnabled)
                configManager.SetConfigValue(configPath, "notifications." + notificationKeys[i], notificationEnabled);

        if (updatePatch.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in (string[])["plugins", "adapters", "host", "skip_major", "restart_on_pending"])
                if (TryGetBool(updatePatch, key, out var enabled))
                    configManager.SetConfigValue(configPath, "update." + key, enabled);
            if (autoUpdateTime is not null)
                configManager.SetConfigValue(configPath, "update.time", autoUpdateTime);
            foreach (var key in (string[])["exclude_plugins", "exclude_adapters"])
                if (TryGetStringArray(updatePatch, key, out var ids))
                    configManager.SetConfigValue(configPath, "update." + key,
                        ids.Select(value => value.Trim()).Where(value => value.Length > 0)
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }

        if (avaloniaTheme is not null)
        {
            AvaloniaIntegration.SetThemeMode(avaloniaTheme);
            configManager.SetConfigValue(configPath, "avalonia_theme", avaloniaTheme);
        }

        if (hasOwners) configManager.SetConfigValue(configPath, "owner_list", ownerList);

        if (hasAdmins) configManager.SetConfigValue(configPath, "admin_list", adminList);

        if (!patch.TryGetProperty("api", out var apiPatch)) return;
        if (apiPatch.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("api 配置必须是对象");

        if (TryGetBool(apiPatch, "enable", out var apiEnable))
        {
            currentApiConfig.Enable = apiEnable;
            configManager.SetConfigValue(configPath, "api.enable", apiEnable);
        }

        if (TryGetBool(apiPatch, "enable_dashboard", out var enableDashboard))
        {
            currentApiConfig.EnableDashboard = enableDashboard;
            configManager.SetConfigValue(configPath, "api.enable_dashboard", enableDashboard);
        }

        if (listenUrls is not null)
        {
            currentApiConfig.ListenUrls = listenUrls;
            configManager.SetConfigValue(configPath, "api.listen_urls", listenUrls);
        }

        if (publicBaseUrls is not null)
        {
            currentApiConfig.PublicBaseUrl = publicBaseUrls;
            configManager.SetConfigValue(configPath, "api.public_base_url", publicBaseUrls);
        }

        // Applied to the running guard at once, so a ban setting does not wait for the file watcher.
        if (banEnabled is { } bansOn)
        {
            currentApiConfig.BanEnabled = bansOn;
            configManager.SetConfigValue(configPath, "api.ban_enabled", bansOn);
        }

        if (banMaxFailures is { } maxFailures)
        {
            currentApiConfig.BanMaxFailures = maxFailures;
            configManager.SetConfigValue(configPath, "api.ban_max_failures", maxFailures);
        }

        if (banFindMinutes is { } findMinutes)
        {
            currentApiConfig.BanFindMinutes = findMinutes;
            configManager.SetConfigValue(configPath, "api.ban_find_minutes", findMinutes);
        }

        if (banMinutes is { } minutes)
        {
            currentApiConfig.BanMinutes = minutes;
            configManager.SetConfigValue(configPath, "api.ban_minutes", minutes);
        }

        if (banIgnore is not null)
        {
            currentApiConfig.BanIgnore = banIgnore;
            configManager.SetConfigValue(configPath, "api.ban_ignore", banIgnore);
        }

        if (trustedProxies is not null)
        {
            currentApiConfig.TrustedProxies = trustedProxies;
            configManager.SetConfigValue(configPath, "api.trusted_proxies", trustedProxies);
        }

        if (!TryGetString(apiPatch, "token", out var token)) return;
        currentApiConfig.Token = token;
        configManager.SetConfigValue(configPath, "api.token", token);
    }

    private static int? ReadRange(JsonElement patch, string key, string label, int min, int max)
    {
        if (!patch.TryGetProperty(key, out var value)) return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= min &&
               number <= max
            ? number
            : throw new InvalidOperationException($"{label}必须是 {min}–{max} 的整数。");
    }

    /// <summary>Trimmed, distinct IP addresses or CIDR ranges, or an error naming the first one that is neither.</summary>
    internal static string[] NormalizeAddressRanges(IEnumerable<string> values, string label)
    {
        var result = new List<string>();
        foreach (var raw in values)
        {
            var value = raw.Trim();
            if (value.Length == 0) continue;
            var slash = value.IndexOf('/');
            var valid = slash < 0
                ? System.Net.IPAddress.TryParse(value, out _)
                : System.Net.IPAddress.TryParse(value[..slash], out var network) &&
                  int.TryParse(value[(slash + 1)..], out var prefix) && prefix >= 0 &&
                  prefix <= network.GetAddressBytes().Length * 8;
            if (!valid)
                throw new InvalidOperationException($"{label}中的「{value}」不是有效的 IP 地址或网段（例如 192.168.1.0/24）。");
            if (!result.Contains(value, StringComparer.OrdinalIgnoreCase)) result.Add(value);
        }

        return [.. result];
    }

    /// <summary>
    ///     Trimmed, non-empty http(s) addresses, or an error naming the first bad one. Listen addresses are what the
    ///     server binds: a host (or * / + for every interface) and an optional port, without a path. Public base URLs
    ///     may carry the path a reverse proxy serves the host under.
    /// </summary>
    internal static string[] NormalizeUrls(IEnumerable<string> values, string label, bool listen)
    {
        var urls = values.Select(value => value.Trim()).Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var url in urls)
        {
            var valid = listen ? IsListenUrl(url) : IsPublicUrl(url);
            if (!valid)
                throw new InvalidOperationException(listen
                    ? $"{label}「{url}」无效，应为 http(s)://主机:端口，例如 http://127.0.0.1:7001 或 http://0.0.0.0:7001。"
                    : $"{label}「{url}」无效，应为完整的 http(s) 地址，例如 https://bot.example.com。");
        }

        return urls;
    }

    private static bool IsListenUrl(string url)
    {
        var match = ListenUrlPattern().Match(url);
        if (!match.Success) return false;
        if (!match.Groups["port"].Success) return true;
        return int.TryParse(match.Groups["port"].Value, out var port) && port is >= 1 and <= 65535;
    }

    private static bool IsPublicUrl(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
               uri.Host.Length > 0 && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
    }

    [GeneratedRegex(@"^https?://(\*|\+|\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?)(?::(?<port>\d{1,5}))?/?$",
        RegexOptions.IgnoreCase)]
    private static partial Regex ListenUrlPattern();

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(propertyName, out var property)) return false;
        if (property.ValueKind != JsonValueKind.String) throw new InvalidOperationException($"{propertyName} 必须是字符串");

        value = property.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryGetNullableString(JsonElement element, string propertyName, out string? value)
    {
        value = null;
        if (!element.TryGetProperty(propertyName, out var property)) return false;
        if (property.ValueKind == JsonValueKind.Null) return true;
        if (property.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException($"{propertyName} 必须是字符串或 null");

        value = property.GetString();
        return true;
    }

    private static bool TryGetBool(JsonElement element, string propertyName, out bool value)
    {
        value = false;
        if (!element.TryGetProperty(propertyName, out var property)) return false;
        if (property.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
            throw new InvalidOperationException($"{propertyName} 必须是布尔值");

        value = property.GetBoolean();
        return true;
    }

    /// <summary>解析平台 ID 数组：同时接受字符串和数字元素（数字会转为字符串）。</summary>
    private static bool TryGetIdArray(JsonElement element, string propertyName, out string[] value)
    {
        value = [];
        if (!element.TryGetProperty(propertyName, out var property)) return false;
        if (property.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"{propertyName} 必须是字符串或数字数组");

        value =
        [
            // Unaccepted JSON kinds are deliberately rejected by the default branch.
            // ReSharper disable once SwitchExpressionHandlesSomeKnownEnumValuesWithExceptionInDefault
            .. property.EnumerateArray().Select(item => item.ValueKind switch
            {
                JsonValueKind.String => item.GetString() ?? string.Empty,
                JsonValueKind.Number => item.GetRawText(),
                _ => throw new InvalidOperationException($"{propertyName} 必须是字符串或数字数组")
            })
        ];
        return true;
    }

    private static bool TryGetStringArray(JsonElement element, string propertyName, out string[] value)
    {
        value = [];
        if (!element.TryGetProperty(propertyName, out var property)) return false;
        if (property.ValueKind != JsonValueKind.Array) throw new InvalidOperationException($"{propertyName} 必须是字符串数组");

        value =
        [
            .. property.EnumerateArray().Select(item =>
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException($"{propertyName} 必须是字符串数组");

                return item.GetString() ?? string.Empty;
            })
        ];
        return true;
    }
}