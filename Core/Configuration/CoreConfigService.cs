using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ShiroBot.Configuration.Schema;
using ShiroBot.Integrations.Avalonia;
using ShiroBot.SDK.Models;
using ShiroBot.Terminal;
using ShiroBot.Update;
using static ShiroBot.Configuration.ConfigPatchValues;

namespace ShiroBot.Configuration;

/// <summary>Validates host settings and persists them to the active core configuration.</summary>
internal sealed partial class CoreConfigService(ConfigManager configManager)
{
    public Task<CoreConfig> LoadAsync() => configManager.LoadCoreConfig();

    public static ConfigSchemaItem[] GetSchema()
    {
        return
        [
            .. ComponentConfigSchemaReader.Read(typeof(CoreConfig).Assembly)
                .Where(item => item.Key is not ("protocols" or "showid"))
                .Select(item => item.Key == "plugin_routes"
                    ? item with
                    {
                        Fields = item.Fields?.Where(field =>
                            field.Key is "default" or "message_prefix").ToArray()
                    }
                    : item)
        ];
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

    private sealed record Change(string Key, object? Value, Action? OnSaved = null);

    public void ApplyPatch(JsonElement patch, ApiHostConfig currentApiConfig)
    {
        if (patch.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("config 必须是对象。");

        // Parse the entire request first. A bad value in any section must leave both disk and runtime untouched.
        var changes = new List<Change>();
        ReadGeneral(patch, changes);
        if (TrySection(patch, "logs", out var logs)) ReadLogs(logs, changes);
        if (TrySection(patch, "plugin_routes", out var routes)) ReadRoutes(routes, changes);
        if (TrySection(patch, "update", out var update)) ReadUpdate(update, changes);
        if (TrySection(patch, "notifications", out var notifications)) ReadNotifications(notifications, changes);
        if (TrySection(patch, "api", out var api)) ReadApi(api, currentApiConfig, changes);

        using var fileLock = ConfigFileLock.Acquire(configManager.CoreConfigPath);
        configManager.ApplyChanges(configManager.CoreConfigPath, changes.Select(change =>
            new TomlChange(change.Key, change.Value,
                change.Value is null ? TomlChangeKind.Remove : TomlChangeKind.Set)));
        foreach (var change in changes) change.OnSaved?.Invoke();
    }

    private static bool TrySection(JsonElement patch, string key, out JsonElement section)
    {
        if (!patch.TryGetProperty(key, out section)) return false;
        if (section.ValueKind != JsonValueKind.Object) throw new InvalidOperationException($"{key} 必须是对象。");
        return true;
    }

    private static string[] NormalizeList(string[] values) =>
        [.. values.Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    private static void ReadGeneral(JsonElement patch, List<Change> changes)
    {
        if (TryGetBool(patch, "showid", out var showId)) changes.Add(new("showid", showId));
        if (TryGetIdArray(patch, "owner_list", out var owners))
            changes.Add(new("owner_list", NormalizePermissionList(owners)));
        if (TryGetIdArray(patch, "admin_list", out var admins))
            changes.Add(new("admin_list", NormalizePermissionList(admins)));
        if (TryGetStringArray(patch, "protocols", out var protocols))
            changes.Add(new("protocols", NormalizeList(protocols)));
        if (TryGetBool(patch, "enable_log", out var log))
            changes.Add(new("enable_log", log, () => ConsoleOutput.IsEnabled = log));
        if (TryGetBool(patch, "disable_console_input", out var disableInput))
            changes.Add(new("disable_console_input", disableInput));
        if (TryGetNullableString(patch, "github_proxy", out var proxy))
            changes.Add(new("github_proxy", proxy ?? string.Empty));
        if (TryGetString(patch, "host_update_repository", out var repository))
            changes.Add(new("host_update_repository", repository));
        if (TryGetBool(patch, "owner_notifications", out var notify))
            changes.Add(new("owner_notifications", notify));

        if (!TryGetString(patch, "avalonia_theme", out var requested)) return;
        var theme = requested.Trim().ToLowerInvariant() switch
        {
            "light" => "Light",
            "dark" => "Dark",
            "auto" or "system" => "Auto",
            _ => throw new InvalidOperationException("avalonia_theme 只能是 Light、Dark 或 Auto。")
        };
        changes.Add(new("avalonia_theme", theme, () => AvaloniaIntegration.SetThemeMode(theme)));
    }

    private static void ReadLogs(JsonElement logs, List<Change> changes)
    {
        if (TryGetBool(logs, "save_to_file", out var save)) changes.Add(new("logs.save_to_file", save));
        if (ReadRange(logs, "retention_days", "日志保留天数", 1, 3650) is { } days)
            changes.Add(new("logs.retention_days", days));
    }

    private static void ReadRoutes(JsonElement routes, List<Change> changes)
    {
        if (TryGetString(routes, "message_prefix", out var prefix))
        {
            changes.Add(new("plugin_routes.message_prefix", prefix));
            // Older dashboards may still submit the retired switch.
            changes.Add(new("plugin_routes.require_message_prefix", null));
        }

        if (!TrySection(routes, "default", out var rule)) return;
        if (TryGetString(rule, "mode", out var mode))
        {
            var normalized = PluginRouteService.NormalizeMode(mode);
            if (normalized == "default") throw new InvalidOperationException("默认路由模式只能是 whitelist 或 blacklist。");
            changes.Add(new("plugin_routes.default.mode", normalized));
        }

        if (TryGetIdArray(rule, "groups", out var groups))
            changes.Add(new("plugin_routes.default.groups",
                groups.Select(value => value.Trim()).Where(value => value.Length > 0).Distinct().ToArray()));
    }

    private static void ReadUpdate(JsonElement update, List<Change> changes)
    {
        if (TryGetString(update, "time", out var time))
        {
            if (!AutoUpdateSchedule.TryParseTime(time, out var parsed))
                throw new InvalidOperationException("update.time 必须是 HH:mm 格式的时间，例如 02:00。");
            changes.Add(new("update.time", parsed.ToString("HH:mm", CultureInfo.InvariantCulture)));
        }

        foreach (var key in (string[])["owner_commands", "plugins", "adapters", "host", "skip_major", "restart_on_pending"])
            if (TryGetBool(update, key, out var enabled)) changes.Add(new("update." + key, enabled));
        foreach (var key in (string[])["exclude_plugins", "exclude_adapters"])
            if (TryGetStringArray(update, key, out var ids)) changes.Add(new("update." + key, NormalizeList(ids)));
    }

    private static void ReadNotifications(JsonElement notifications, List<Change> changes)
    {
        foreach (var key in (string[])["host_updates", "plugin_updates", "adapter_updates", "new_logins"])
            if (TryGetBool(notifications, key, out var enabled))
                changes.Add(new("notifications." + key, enabled));
    }

    private static void ReadApi(JsonElement api, ApiHostConfig current, List<Change> changes)
    {
        if (TryGetString(api, "token", out var token))
        {
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("运行中的 API 令牌不能设为空；可在控制台执行 api token 生成新令牌。");
            changes.Add(new("api.token", token, () => current.Token = token));
        }

        if (TryGetBool(api, "enable", out var enable))
            changes.Add(new("api.enable", enable, () => current.Enable = enable));
        if (TryGetBool(api, "enable_dashboard", out var dashboard))
            changes.Add(new("api.enable_dashboard", dashboard, () => current.EnableDashboard = dashboard));
        if (TryGetStringArray(api, "listen_urls", out var requestedListen))
        {
            var urls = NormalizeUrls(requestedListen, "监听地址", true);
            changes.Add(new("api.listen_urls", urls, () => current.ListenUrls = urls));
        }

        if (TryGetStringArray(api, "public_base_url", out var requestedPublic))
        {
            var urls = NormalizeUrls(requestedPublic, "外部基础 URL", false);
            changes.Add(new("api.public_base_url", urls, () => current.PublicBaseUrl = urls));
        }

        if (TryGetBool(api, "ban_enabled", out var ban))
            changes.Add(new("api.ban_enabled", ban, () => current.BanEnabled = ban));
        if (ReadRange(api, "ban_max_failures", "封禁前允许错误次数", 1, 1000) is { } failures)
            changes.Add(new("api.ban_max_failures", failures, () => current.BanMaxFailures = failures));
        if (ReadRange(api, "ban_find_minutes", "统计时间", 1, 1440) is { } window)
            changes.Add(new("api.ban_find_minutes", window, () => current.BanFindMinutes = window));
        if (ReadRange(api, "ban_minutes", "封禁时长", 1, 525600) is { } duration)
            changes.Add(new("api.ban_minutes", duration, () => current.BanMinutes = duration));
        if (TryGetStringArray(api, "ban_ignore", out var ignore))
        {
            var addresses = NormalizeAddressRanges(ignore, "不封禁的地址");
            changes.Add(new("api.ban_ignore", addresses, () => current.BanIgnore = addresses));
        }

        if (TryGetStringArray(api, "trusted_proxies", out var proxies))
        {
            var addresses = NormalizeAddressRanges(proxies, "可信反向代理");
            changes.Add(new("api.trusted_proxies", addresses, () => current.TrustedProxies = addresses));
        }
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

    internal static bool IsListenUrl(string url)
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
