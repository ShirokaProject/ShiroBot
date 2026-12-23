using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Logging;

namespace ShiroBot.Hosting.Http;

/// <summary>
///     Watches API key use. A client IP that sends wrong keys too often is refused for a while (like fail2ban);
///     sign-ins and failures go to the 登录 log; a device (IP and User-Agent) never seen before is reported to the
///     owners. Bans live in memory and end with the process.
/// </summary>
internal sealed class ApiAccessGuard
{
    internal const string LogSource = HostLogHub.LogSourceKind.Login;
    internal const string DeviceTokenHeader = "X-ShiroBot-Device-Token";
    internal const string ClientFingerprintHeader = "X-ShiroBot-Client-Fingerprint";
    internal const string DeviceTokenQueryParam = "device_token";

    // Requests of one client closer together than this are one sign-in, not one per poll.
    internal static readonly TimeSpan SessionGap = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan KnownDeviceRetention = TimeSpan.FromDays(180);
    private const int MaxKnownDevices = 500;
    private const int MaxLoggedUserAgentLength = 512;

    private readonly ApiHostConfig _config;
    private readonly HostLogHub _logs;
    private readonly TimeProvider _clock;
    private readonly string? _knownDevicesPath;
    private readonly Func<string, CancellationToken, Task> _notifyNewDevice;
    private readonly Lock _lock = new();
    private readonly Dictionary<IPAddress, Queue<DateTimeOffset>> _failures = [];
    private readonly ConcurrentDictionary<IPAddress, DateTimeOffset> _bans = new();
    private readonly Dictionary<string, DateTimeOffset> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _issuedTokens = new(StringComparer.Ordinal);
    private readonly Dictionary<string, KnownDevice> _knownDevices;

    public ApiAccessGuard(ApiHostConfig config, HostLogHub logs, string? knownDevicesPath,
        Func<string, CancellationToken, Task> notifyNewDevice, TimeProvider? clock = null)
    {
        _config = config;
        _logs = logs;
        _clock = clock ?? TimeProvider.System;
        _knownDevicesPath = knownDevicesPath;
        _notifyNewDevice = notifyNewDevice;
        _knownDevices = LoadKnownDevices(knownDevicesPath);
        logs.RegisterSource(LogSource, "登录成功、密钥错误和封禁记录", "API 登录", HostLogHub.LogSourceKind.Login);
    }

    /// <summary>The address the request came from; behind a trusted proxy, the client it forwarded for.</summary>
    public IPAddress ResolveClientAddress(HttpContext context)
    {
        var peer = Normalize(context.Connection.RemoteIpAddress ?? IPAddress.None);
        if (!Matches(peer, _config.TrustedProxies)) return peer;

        // The right-most address not added by a trusted proxy is the client; anything left of it can be forged.
        var forwarded = context.Request.Headers["X-Forwarded-For"].ToString()
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (var i = forwarded.Length - 1; i >= 0; i--)
        {
            if (!TryParseAddress(forwarded[i], out var address)) return peer;
            if (!Matches(address, _config.TrustedProxies)) return address;
        }

        return forwarded.Length > 0 && TryParseAddress(forwarded[0], out var first) ? first : peer;
    }

    /// <summary>When the address is banned, the time the ban ends.</summary>
    public DateTimeOffset? GetBanEnd(IPAddress address)
    {
        if (!_config.BanEnabled || !_bans.TryGetValue(address, out var until)) return null;
        if (until > _clock.GetUtcNow()) return until;
        _bans.TryRemove(new KeyValuePair<IPAddress, DateTimeOffset>(address, until));
        return null;
    }

    /// <summary>A request with a key that did not match. Bans the address once it has failed too often.</summary>
    public void RecordFailure(IPAddress address, string? userAgent)
    {
        var now = _clock.GetUtcNow();
        var fullUa = FormatUserAgent(userAgent);
        if (!_config.BanEnabled || Matches(address, _config.BanIgnore))
        {
            _logs.Record(LogSource, "warning", $"密钥错误：{address}，{fullUa}");
            return;
        }

        int count;
        lock (_lock)
        {
            if (!_failures.TryGetValue(address, out var times)) _failures[address] = times = new Queue<DateTimeOffset>();
            var window = TimeSpan.FromMinutes(Math.Max(1, _config.BanFindMinutes));
            while (times.Count > 0 && now - times.Peek() > window) times.Dequeue();
            times.Enqueue(now);
            count = times.Count;
            if (count >= Math.Max(1, _config.BanMaxFailures))
            {
                times.Clear();
                _failures.Remove(address);
                var until = now + TimeSpan.FromMinutes(Math.Max(1, _config.BanMinutes));
                _bans[address] = until;
                _logs.Record(LogSource, "error",
                    $"已封禁 {address}：{_config.BanFindMinutes} 分钟内密钥错误 {count} 次，" +
                    $"至 {until.ToLocalTime():yyyy-MM-dd HH:mm} 解除（{fullUa}）");
                return;
            }

            PruneFailures(now, window);
        }

        _logs.Record(LogSource, "warning",
            $"密钥错误：{address}，{fullUa}（{_config.BanFindMinutes} 分钟内第 {count} 次，{_config.BanMaxFailures} 次后封禁）");
    }

    /// <summary>
    ///     A request with the right key. Logs a sign-in once per session of a client and reports a device never seen
    ///     before. Returns the notification task, if one was started, for tests.
    /// </summary>
    public Task RecordSuccess(IPAddress address, string? userAgent)
    {
        return RecordSuccess(address, userAgent, default).Notification;
    }

    /// <summary>
    ///     A request with the right key and optional browser Dashboard client identity. Browser clients negotiate a
    ///     persistent device token (backed by their fingerprint) so IP jumps and browser updates stay one known device
    ///     without re-alerting or spamming sign-in logs; direct API clients remain IP + User-Agent based.
    /// </summary>
    public SignInResult RecordSuccess(IPAddress address, string? userAgent, ApiClientIdentity client)
    {
        var now = _clock.GetUtcNow();
        var fullUa = FormatUserAgent(userAgent);
        var normalizedToken = NormalizeOpaqueId(client.DeviceToken);
        var normalizedFp = NormalizeOpaqueId(client.ClientFingerprint);
        var tokenKey = normalizedToken is null ? null : "dev:" + HashOpaque(normalizedToken);
        var fpKey = normalizedFp is null ? null : "fp:" + HashOpaque(normalizedFp);
        var isBrowserClient = tokenKey is not null || fpKey is not null;
        var ipUaKey = DeviceKey(address, userAgent);
        var uaKey = KnownDeviceKey(address, userAgent);

        bool newDevice;
        string? issuedToken = null;
        lock (_lock)
        {
            _failures.Remove(address);

            if (isBrowserClient)
            {
                string? matchedKey = null;
                KnownDevice? known = null;

                if (tokenKey is not null && _knownDevices.TryGetValue(tokenKey, out var byToken))
                {
                    matchedKey = tokenKey;
                    known = byToken;
                }
                else if (fpKey is not null)
                {
                    if (_knownDevices.TryGetValue(fpKey, out var byFp))
                    {
                        matchedKey = fpKey;
                        known = byFp;
                    }
                    else
                    {
                        foreach (var pair in _knownDevices)
                            if (string.Equals(pair.Value.FingerprintKey, fpKey, StringComparison.Ordinal))
                            {
                                matchedKey = pair.Key;
                                known = pair.Value;
                                break;
                            }
                    }
                }

                // Upgrade legacy UA / IP+UA entries from older hosts/Dashboards without triggering a false alert.
                if (known is null)
                {
                    if (!string.IsNullOrWhiteSpace(userAgent) &&
                        _knownDevices.TryGetValue(uaKey, out var byLegacyUa) &&
                        byLegacyUa.FingerprintKey is null)
                    {
                        matchedKey = uaKey;
                        known = byLegacyUa;
                    }
                    else if (_knownDevices.TryGetValue(ipUaKey, out var byLegacyIpUa) &&
                             byLegacyIpUa.FingerprintKey is null)
                    {
                        matchedKey = ipUaKey;
                        known = byLegacyIpUa;
                    }
                }

                string canonicalKey;
                var migrated = false;
                if (matchedKey is not null && matchedKey.StartsWith("dev:", StringComparison.Ordinal))
                {
                    newDevice = false;
                    if (string.Equals(tokenKey, matchedKey, StringComparison.Ordinal))
                    {
                        canonicalKey = matchedKey;
                    }
                    else if (_issuedTokens.TryGetValue(matchedKey, out var recentToken))
                    {
                        canonicalKey = matchedKey;
                        issuedToken = recentToken;
                    }
                    else
                    {
                        var freshToken = GenerateDeviceToken();
                        canonicalKey = "dev:" + HashOpaque(freshToken);
                        _knownDevices.Remove(matchedKey);
                        if (_sessions.Remove(matchedKey, out var prevSession)) _sessions[canonicalKey] = prevSession;
                        _issuedTokens[canonicalKey] = freshToken;
                        issuedToken = freshToken;
                        migrated = true;
                    }
                }
                else if (matchedKey is not null)
                {
                    newDevice = false;
                    var freshToken = GenerateDeviceToken();
                    canonicalKey = "dev:" + HashOpaque(freshToken);
                    _knownDevices.Remove(matchedKey);
                    if (_sessions.Remove(matchedKey, out var prevSession)) _sessions[canonicalKey] = prevSession;
                    if (_sessions.Remove(ipUaKey, out var legacySession) &&
                        (!_sessions.TryGetValue(canonicalKey, out var existing) || legacySession > existing))
                        _sessions[canonicalKey] = legacySession;
                    _issuedTokens[canonicalKey] = freshToken;
                    issuedToken = freshToken;
                    migrated = true;
                }
                else
                {
                    newDevice = true;
                    var freshToken = GenerateDeviceToken();
                    canonicalKey = "dev:" + HashOpaque(freshToken);
                    _issuedTokens[canonicalKey] = freshToken;
                    issuedToken = freshToken;
                    migrated = true;
                }

                var updatedFingerprint = fpKey ?? known?.FingerprintKey;
                var addressChanged = !string.Equals(known?.Address, address.ToString(), StringComparison.Ordinal);
                var fpChanged = !string.Equals(known?.FingerprintKey, updatedFingerprint, StringComparison.Ordinal);

                if (!newDevice && _sessions.TryGetValue(canonicalKey, out var last) && now - last < SessionGap)
                {
                    _sessions[canonicalKey] = now;
                    _knownDevices[canonicalKey] = new KnownDevice(address.ToString(), fullUa,
                        known?.FirstSeen ?? now, now, updatedFingerprint);
                    if (migrated || fpChanged || addressChanged) SaveKnownDevices(now);
                    return new SignInResult(Task.CompletedTask, issuedToken);
                }

                _sessions[canonicalKey] = now;
                PruneSessions(now);
                _knownDevices[canonicalKey] = new KnownDevice(address.ToString(), fullUa,
                    known?.FirstSeen ?? now, now, updatedFingerprint);
                SaveKnownDevices(now);
            }
            else
            {
                if (_sessions.TryGetValue(ipUaKey, out var last) && now - last < SessionGap)
                {
                    _sessions[ipUaKey] = now;
                    return new SignInResult(Task.CompletedTask, null);
                }

                _sessions[ipUaKey] = now;
                PruneSessions(now);

                // Older versions keyed known devices by IP and User-Agent. Migrate that entry
                // when this client returns from the same address after upgrading.
                if (!_knownDevices.TryGetValue(uaKey, out var known) && uaKey != ipUaKey)
                    _knownDevices.Remove(ipUaKey, out known);
                newDevice = known is null;
                _knownDevices[uaKey] = new KnownDevice(address.ToString(), fullUa,
                    known?.FirstSeen ?? now, now);
                SaveKnownDevices(now);
            }
        }

        _logs.Record(LogSource, "info", $"登录成功：{address}，{fullUa}{(newDevice ? "（新设备）" : "")}");
        if (!newDevice) return new SignInResult(Task.CompletedTask, issuedToken);
        var notification = NotifyAsync(
            $"【ShiroBot 安全提醒】新设备登录了宿主 API\n时间：{now.ToLocalTime():yyyy-MM-dd HH:mm:ss}\nIP：{address}\nUserAgent：{fullUa}\n" +
            "不是你本人的话，请在控制台执行 api token 更换 API 密钥。");
        return new SignInResult(notification, issuedToken);
    }

    /// <summary>Lifts bans: one address, or every one when it is null. Returns how many were lifted.</summary>
    public int Unban(IPAddress? address)
    {
        lock (_lock)
        {
            if (address is not null)
            {
                _failures.Remove(address);
                return _bans.TryRemove(address, out _) ? 1 : 0;
            }

            var count = _bans.Count;
            _bans.Clear();
            _failures.Clear();
            return count;
        }
    }

    public IReadOnlyList<(IPAddress Address, DateTimeOffset Until)> GetBans()
    {
        var now = _clock.GetUtcNow();
        return [.. _bans.Where(pair => pair.Value > now).Select(pair => (pair.Key, pair.Value)).OrderBy(ban => ban.Value)];
    }

    private async Task NotifyAsync(string text)
    {
        try
        {
            await _notifyNewDevice(text, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logs.Record(LogSource, "warning", "新设备登录通知发送失败: " + ex.Message);
        }
    }

    private void PruneFailures(DateTimeOffset now, TimeSpan window)
    {
        if (_failures.Count <= 1000) return;
        foreach (var (address, times) in _failures.ToArray())
            if (times.Count == 0 || now - times.Last() > window)
                _failures.Remove(address);
    }

    private void PruneSessions(DateTimeOffset now)
    {
        if (_sessions.Count <= 1000) return;
        foreach (var stale in _sessions.Where(pair => now - pair.Value >= SessionGap).Select(pair => pair.Key)
                     .ToArray())
            _sessions.Remove(stale);
    }

    private static string? NormalizeOpaqueId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length is < 16 or > 128) return null;
        foreach (var ch in trimmed)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.'))
                return null;
        return trimmed;
    }

    private static string HashOpaque(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexStringLower(bytes, 0, 16);
    }

    private static string GenerateDeviceToken()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    // Session throttling remains per IP and User-Agent.
    private static string DeviceKey(IPAddress address, string? userAgent)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(address + "\n" + (userAgent ?? string.Empty).Trim()));
        return Convert.ToHexStringLower(bytes, 0, 16);
    }

    // A browser User-Agent fingerprint survives IP changes. Unknown clients remain per-IP
    // so requests without a User-Agent are not all treated as one device.
    private static string KnownDeviceKey(IPAddress address, string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return DeviceKey(address, userAgent);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(userAgent.Trim()));
        return "ua:" + Convert.ToHexStringLower(bytes, 0, 16);
    }

    /// <summary>A short, readable description of a User-Agent, e.g. "Chrome · macOS".</summary>
    internal static string DescribeUserAgent(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return "未知客户端";
        var ua = userAgent;
        var browser =
            ua.Contains("Edg/", StringComparison.Ordinal) ? "Edge" :
            ua.Contains("OPR/", StringComparison.Ordinal) ? "Opera" :
            ua.Contains("Firefox/", StringComparison.Ordinal) ? "Firefox" :
            ua.Contains("Chrome/", StringComparison.Ordinal) ? "Chrome" :
            ua.Contains("Safari/", StringComparison.Ordinal) ? "Safari" :
            ua.StartsWith("curl/", StringComparison.OrdinalIgnoreCase) ? "curl" :
            ua.Contains("python", StringComparison.OrdinalIgnoreCase) ? "Python" :
            null;
        var system =
            ua.Contains("Windows", StringComparison.Ordinal) ? "Windows" :
            ua.Contains("iPhone", StringComparison.Ordinal) || ua.Contains("iPad", StringComparison.Ordinal) ? "iOS" :
            ua.Contains("Android", StringComparison.Ordinal) ? "Android" :
            ua.Contains("Mac OS X", StringComparison.Ordinal) ? "macOS" :
            ua.Contains("Linux", StringComparison.Ordinal) ? "Linux" :
            null;
        if (browser is not null && system is not null) return $"{browser} · {system}";
        var label = browser ?? system;
        if (label is not null) return label;
        var trimmed = ua.Trim();
        return trimmed.Length <= 60 ? trimmed : trimmed[..60] + "…";
    }

    internal static string FormatUserAgent(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return "未知客户端";
        var cleaned = string.Concat(userAgent.Trim().Select(character => char.IsControl(character) ? ' ' : character));
        return cleaned.Length <= MaxLoggedUserAgentLength
            ? cleaned
            : cleaned[..MaxLoggedUserAgentLength] + "…";
    }

    internal static bool Matches(IPAddress address, IEnumerable<string> entries)
    {
        address = Normalize(address);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            var text = entry.Trim();
            var slash = text.IndexOf('/');
            if (slash < 0)
            {
                if (TryParseAddress(text, out var exact) && exact.Equals(address)) return true;
                continue;
            }

            if (!TryParseAddress(text[..slash], out var network) ||
                !int.TryParse(text[(slash + 1)..], out var prefix) ||
                network.AddressFamily != address.AddressFamily) continue;
            // Compared bit by bit, so "192.168.1.5/24" works as well as "192.168.1.0/24".
            var networkBytes = network.GetAddressBytes();
            var addressBytes = address.GetAddressBytes();
            if (prefix < 0 || prefix > networkBytes.Length * 8) continue;
            var full = prefix / 8;
            var rest = prefix % 8;
            if (!networkBytes.AsSpan(0, full).SequenceEqual(addressBytes.AsSpan(0, full))) continue;
            if (rest == 0) return true;
            var mask = (byte)(0xFF << (8 - rest));
            if ((networkBytes[full] & mask) == (addressBytes[full] & mask)) return true;
        }

        return false;
    }

    private static bool TryParseAddress(string text, out IPAddress address)
    {
        // X-Forwarded-For may carry a port ("203.0.113.5:4711", "[2001:db8::1]:4711").
        if (IPEndPoint.TryParse(text.Trim(), out var endpoint))
        {
            address = Normalize(endpoint.Address);
            return true;
        }

        address = IPAddress.None;
        return false;
    }

    private static IPAddress Normalize(IPAddress address)
    {
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    private Dictionary<string, KnownDevice> LoadKnownDevices(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
                return JsonSerializer.Deserialize<Dictionary<string, KnownDevice>>(File.ReadAllText(path)) ??
                       new Dictionary<string, KnownDevice>(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logs.Record(LogSource, "warning", "读取已登录设备记录失败，所有设备将视为新设备: " + ex.Message);
        }

        return new Dictionary<string, KnownDevice>(StringComparer.Ordinal);
    }

    private void SaveKnownDevices(DateTimeOffset now)
    {
        foreach (var stale in _knownDevices.Where(pair => now - pair.Value.LastSeen > KnownDeviceRetention)
                     .Select(pair => pair.Key).ToArray())
        {
            _knownDevices.Remove(stale);
            _issuedTokens.Remove(stale);
        }

        foreach (var oldest in _knownDevices.OrderBy(pair => pair.Value.LastSeen)
                     .Take(Math.Max(0, _knownDevices.Count - MaxKnownDevices)).Select(pair => pair.Key).ToArray())
        {
            _knownDevices.Remove(oldest);
            _issuedTokens.Remove(oldest);
        }

        if (_knownDevicesPath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_knownDevicesPath)!);
            var temporary = _knownDevicesPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_knownDevices));
            File.Move(temporary, _knownDevicesPath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logs.Record(LogSource, "warning", "保存已登录设备记录失败: " + ex.Message);
        }
    }

    internal sealed record KnownDevice(
        string Address,
        string Device,
        DateTimeOffset FirstSeen,
        DateTimeOffset LastSeen,
        string? FingerprintKey = null);
}

internal readonly record struct ApiClientIdentity(string? DeviceToken, string? ClientFingerprint);

internal readonly record struct SignInResult(Task Notification, string? IssuedDeviceToken);
