using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Http;
using ShiroBot.Hosting.Logging;

namespace ShiroBot.Verification;

/// <summary>Wrong-key bans, the 登录 log, new-device notices and the per-kind owner notification switches.</summary>
internal static class ApiAccessGuardVerification
{
    private static readonly IPAddress Attacker = IPAddress.Parse("203.0.113.5");

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "ShiroBot.AccessGuard", Guid.NewGuid().ToString("N"));
        try
        {
            VerifyBans();
            VerifyClientAddress();
            await VerifySignInsAsync(Path.Combine(root, "devices.json"));
            await VerifyHttpAsync();
            await VerifyNotificationKindsAsync();
            Console.WriteLine("API wrong-key bans, client address, sign-in log, new-device notice and notification kinds verification passed.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void VerifyBans()
    {
        var clock = new AutoUpdateTestClock(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        var config = new ApiHostConfig { BanMaxFailures = 3, BanFindMinutes = 10, BanMinutes = 30, BanIgnore = ["10.1.2.3/8"] };
        using var logs = new HostLogHub();
        var guard = new ApiAccessGuard(config, logs, null, (_, _) => Task.CompletedTask, clock);

        guard.RecordFailure(Attacker, "curl/8");
        guard.RecordFailure(Attacker, "curl/8");
        Check(guard.GetBanEnd(Attacker) is null, "Banned before reaching the allowed failures.");
        guard.RecordFailure(Attacker, "curl/8");
        Check(guard.GetBanEnd(Attacker) is not null, "Not banned after the allowed failures.");
        Check(guard.GetBans().Single().Address.Equals(Attacker), "The ban is not listed.");
        clock.Advance(TimeSpan.FromMinutes(31));
        Check(guard.GetBanEnd(Attacker) is null, "The ban did not end.");

        // Failures older than the window do not count; a right key starts the count again.
        guard.RecordFailure(Attacker, null);
        guard.RecordFailure(Attacker, null);
        clock.Advance(TimeSpan.FromMinutes(11));
        guard.RecordFailure(Attacker, null);
        Check(guard.GetBanEnd(Attacker) is null, "Failures outside the window were counted.");
        guard.RecordFailure(Attacker, null);
        _ = guard.RecordSuccess(Attacker, null);
        guard.RecordFailure(Attacker, null);
        guard.RecordFailure(Attacker, null);
        Check(guard.GetBanEnd(Attacker) is null, "A right key did not reset the failures.");

        // Ignored ranges are never banned, written with host bits or not.
        var inRange = IPAddress.Parse("10.200.0.1");
        for (var i = 0; i < 10; i++) guard.RecordFailure(inRange, null);
        Check(guard.GetBanEnd(inRange) is null, "An ignored range was banned.");

        guard.RecordFailure(Attacker, null);
        Check(guard.GetBanEnd(Attacker) is not null && guard.Unban(Attacker) == 1 && guard.GetBanEnd(Attacker) is null,
            "Unbanning one address did not lift its ban.");

        config.BanEnabled = false;
        for (var i = 0; i < 10; i++) guard.RecordFailure(Attacker, null);
        Check(guard.GetBanEnd(Attacker) is null, "Bans applied while turned off.");

        var history = logs.GetHistory(ApiAccessGuard.LogSource, 100).Select(entry => entry.Message).ToArray();
        Check(history.Any(message => message.StartsWith("已封禁 203.0.113.5", StringComparison.Ordinal) &&
                                     message.Contains("（curl/8）", StringComparison.Ordinal)) &&
              history.Any(message => message.StartsWith("密钥错误：203.0.113.5，curl/8", StringComparison.Ordinal)),
            "Failures and bans with full User-Agent are missing from the 登录 log.");
    }

    private static void VerifyClientAddress()
    {
        using var logs = new HostLogHub();
        var guard = new ApiAccessGuard(new ApiHostConfig(), logs, null, (_, _) => Task.CompletedTask);

        Check(Resolve("127.0.0.1", "198.51.100.7, 127.0.0.1").Equals(IPAddress.Parse("198.51.100.7")),
            "A trusted proxy's X-Forwarded-For was not used.");
        Check(Resolve("::ffff:127.0.0.1", "198.51.100.8:5555").Equals(IPAddress.Parse("198.51.100.8")),
            "A mapped loopback proxy or a forwarded port was not understood.");
        Check(Resolve("203.0.113.9", "198.51.100.7").Equals(IPAddress.Parse("203.0.113.9")),
            "X-Forwarded-For from an untrusted address was believed.");
        Check(Resolve("127.0.0.1", "").Equals(IPAddress.Loopback), "A proxy without X-Forwarded-For lost its address.");
        // The left-most entry can be forged by the client; the proxy's own view of the client is the last entry.
        Check(Resolve("127.0.0.1", "1.2.3.4, 198.51.100.7").Equals(IPAddress.Parse("198.51.100.7")),
            "A forged left-most X-Forwarded-For entry was believed.");
        return;

        IPAddress Resolve(string peer, string forwarded)
        {
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            if (forwarded.Length > 0) context.Request.Headers["X-Forwarded-For"] = forwarded;
            return guard.ResolveClientAddress(context);
        }
    }

    private static async Task VerifySignInsAsync(string devicesPath)
    {
        var clock = new AutoUpdateTestClock(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        using var logs = new HostLogHub();
        var notices = new List<string>();
        Func<string, CancellationToken, Task> notify = (text, _) =>
        {
            notices.Add(text);
            return Task.CompletedTask;
        };
        var guard = new ApiAccessGuard(new ApiHostConfig(), logs, devicesPath, notify, clock);
        const string chrome = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 Chrome/131.0 Safari/537.36";

        await guard.RecordSuccess(Attacker, chrome);
        await guard.RecordSuccess(Attacker, chrome);
        clock.Advance(TimeSpan.FromMinutes(5));
        await guard.RecordSuccess(Attacker, chrome);
        Check(notices.Count == 1 && notices[0].Contains("203.0.113.5") &&
              notices[0].Contains($"UserAgent：{chrome}", StringComparison.Ordinal) &&
              !notices[0].Contains("设备：", StringComparison.Ordinal),
            "A new device was not reported once with its address and complete User-Agent.");
        clock.Advance(ApiAccessGuard.SessionGap + TimeSpan.FromMinutes(1));
        await guard.RecordSuccess(Attacker, chrome);
        await guard.RecordSuccess(Attacker, "curl/8.7.1");
        Check(notices.Count == 2 && notices[1].Contains("UserAgent：curl/8.7.1", StringComparison.Ordinal) &&
              !notices[1].Contains("设备：", StringComparison.Ordinal),
            "Another browser on the same address was not reported with its complete User-Agent.");

        // Changing IP for the same browser starts a session and updates its address without another alert.
        clock.Advance(ApiAccessGuard.SessionGap + TimeSpan.FromMinutes(1));
        await guard.RecordSuccess(IPAddress.Parse("198.51.100.20"), chrome);
        Check(notices.Count == 2, "A known browser was reported again after its IP changed.");

        var signIns = logs.GetHistory(ApiAccessGuard.LogSource, 100).Select(entry => entry.Message)
            .Where(message => message.StartsWith("登录成功", StringComparison.Ordinal)).ToArray();
        Check(signIns.Length == 4 && signIns.Count(message => message.EndsWith("（新设备）", StringComparison.Ordinal)) == 2 &&
              signIns.Any(message => message.Contains($"，{chrome}（新设备）", StringComparison.Ordinal)) &&
              signIns.Any(message => message.Contains("，curl/8.7.1（新设备）", StringComparison.Ordinal)),
            "Polling within a session logged more than one sign-in, or full User-Agent was not logged.");

        // Known direct API fingerprints survive a restart and another address change.
        var restarted = new ApiAccessGuard(new ApiHostConfig(), logs, devicesPath, notify, clock);
        await restarted.RecordSuccess(IPAddress.Parse("198.51.100.21"), chrome);
        Check(notices.Count == 2, "A device seen before the restart was reported as new.");
        Check(ApiAccessGuard.DescribeUserAgent(null) == "未知客户端", "A request without User-Agent is not described.");

        // Browser Dashboard negotiation: fingerprint + host-issued device token survives IP jumps,
        // Chrome version upgrades, and host restarts without re-alerting or spamming sign-in logs.
        var browserNotices = new List<string>();
        using var browserLogs = new HostLogHub();
        var browserDevicesPath = Path.Combine(Path.GetDirectoryName(devicesPath)!, "browser-devices.json");
        var browserGuard = new ApiAccessGuard(new ApiHostConfig(), browserLogs, browserDevicesPath,
            (text, _) =>
            {
                browserNotices.Add(text);
                return Task.CompletedTask;
            }, clock);
        const string fp1 = "fp1.0123456789abcdef0123456789abcdef01234567";
        const string fp2 = "fp1.fedcba9876543210fedcba9876543210fedcba98";
        const string chromeUpgraded = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 Chrome/135.0 Safari/537.36";

        var firstBrowser = browserGuard.RecordSuccess(IPAddress.Parse("203.0.113.10"), chrome, new(null, fp1));
        await firstBrowser.Notification;
        Check(!string.IsNullOrEmpty(firstBrowser.IssuedDeviceToken), "Browser client did not receive a device token.");
        Check(browserNotices.Count == 1, "First browser sign-in did not send one new-device alert.");

        // Concurrent request with same fingerprint before token is persisted gets the same token and no extra log/alert.
        var concurrentBrowser = browserGuard.RecordSuccess(IPAddress.Parse("203.0.113.10"), chrome, new(null, fp1));
        await concurrentBrowser.Notification;
        Check(concurrentBrowser.IssuedDeviceToken == firstBrowser.IssuedDeviceToken && browserNotices.Count == 1,
            "Concurrent first browser request should share the negotiated token without alerting again.");

        // Rapid IP jumps within the same session using the negotiated token must not spam sign-in logs or alerts.
        var ipJump1 = browserGuard.RecordSuccess(IPAddress.Parse("198.51.100.31"), chrome, new(firstBrowser.IssuedDeviceToken, fp1));
        var ipJump2 = browserGuard.RecordSuccess(IPAddress.Parse("198.51.100.32"), chrome, new(firstBrowser.IssuedDeviceToken, fp1));
        await ipJump1.Notification;
        await ipJump2.Notification;
        Check(ipJump1.IssuedDeviceToken is null && ipJump2.IssuedDeviceToken is null && browserNotices.Count == 1,
            "Recognized browser device token should not re-issue a token or alert on IP jumps.");

        var browserSignIns = browserLogs.GetHistory(ApiAccessGuard.LogSource, 100).Select(entry => entry.Message)
            .Where(message => message.StartsWith("登录成功", StringComparison.Ordinal)).ToArray();
        Check(browserSignIns.Length == 1 && browserSignIns[0].Contains(chrome, StringComparison.Ordinal),
            "IP jumps within a negotiated browser session should not log duplicate sign-ins.");

        // After restart, session gap, IP change, and Chrome minor version upgrade, the saved device token stays known.
        clock.Advance(ApiAccessGuard.SessionGap + TimeSpan.FromMinutes(1));
        var restartedBrowser = new ApiAccessGuard(new ApiHostConfig(), browserLogs, browserDevicesPath,
            (text, _) =>
            {
                browserNotices.Add(text);
                return Task.CompletedTask;
            }, clock);
        var nextSession = restartedBrowser.RecordSuccess(IPAddress.Parse("198.51.100.99"), chromeUpgraded,
            new(firstBrowser.IssuedDeviceToken, fp1));
        await nextSession.Notification;
        Check(browserNotices.Count == 1 && nextSession.IssuedDeviceToken is null,
            "Saved browser device token must stay trusted across restarts, IP changes, and UA updates.");

        // A different browser profile (different fingerprint, no token) with the same UA is still flagged as new.
        var otherBrowser = restartedBrowser.RecordSuccess(IPAddress.Parse("198.51.100.99"), chromeUpgraded, new(null, fp2));
        await otherBrowser.Notification;
        Check(browserNotices.Count == 2 && !string.IsNullOrEmpty(otherBrowser.IssuedDeviceToken),
            "A different browser fingerprint with the same UA must still be reported as a new device.");

        // Direct API call (no fingerprint/token) never receives a negotiated token.
        var directApi = restartedBrowser.RecordSuccess(IPAddress.Parse("203.0.113.50"), "python-httpx/0.28", default);
        await directApi.Notification;
        Check(directApi.IssuedDeviceToken is null && browserNotices.Count == 3,
            "Direct API clients must not receive a negotiated device token and must still alert when new.");
    }

    private static async Task VerifyHttpAsync()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)reservation.LocalEndpoint).Port}";
        reservation.Stop();
        using var hub = new HostLogHub();
        var web = new WebHostContext(origin, false);
        var bot = new BotContext(null, [], [], web, hub);
        var endpoints = new DiagnosticsEndpoints(bot, new ContactDirectory(bot), null!, hub);
        // The test talks to loopback, so loopback is neither ignored nor a trusted proxy here.
        var config = new ApiHostConfig
        {
            Enable = true, EnableDashboard = false, ListenUrls = [origin], Token = "guard-test",
            BanMaxFailures = 3, BanIgnore = [], TrustedProxies = []
        };
        var guard = new ApiAccessGuard(config, hub, null, (_, _) => Task.CompletedTask);
        await using var server = new HostHttpServer(Options.Create(config), [endpoints], web, guard);
        await server.StartAsync(CancellationToken.None);
        using var client = new HttpClient { BaseAddress = new Uri(origin) };

        for (var i = 0; i < 5; i++) await Expect(HttpStatusCode.Unauthorized, null);
        await Expect(HttpStatusCode.OK, "guard-test");
        await Expect(HttpStatusCode.Unauthorized, "wrong");
        await Expect(HttpStatusCode.Unauthorized, "wrong");
        await Expect(HttpStatusCode.Unauthorized, "wrong");
        // Banned: even the right key is refused until the ban ends.
        await Expect(HttpStatusCode.Forbidden, "guard-test");
        await Expect(HttpStatusCode.Forbidden, "guard-test", "/api/v1/debug/self");
        guard.Unban(null);
        await Expect(HttpStatusCode.OK, "guard-test");

        // HTTP device-token negotiation: direct API gets no device token; browser fingerprint receives one.
        using (var directRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/logs/sources"))
        {
            directRequest.Headers.Authorization = new("Bearer", "guard-test");
            using var directResponse = await client.SendAsync(directRequest);
            Check(directResponse.StatusCode == HttpStatusCode.OK &&
                  !directResponse.Headers.Contains(ApiAccessGuard.DeviceTokenHeader),
                "Direct API request should not receive a negotiated device token header.");
        }

        string negotiatedToken;
        using (var browserRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/logs/sources"))
        {
            browserRequest.Headers.Authorization = new("Bearer", "guard-test");
            browserRequest.Headers.TryAddWithoutValidation(ApiAccessGuard.ClientFingerprintHeader,
                "fp1.aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
            using var browserResponse = await client.SendAsync(browserRequest);
            var issued = browserResponse.Headers.TryGetValues(ApiAccessGuard.DeviceTokenHeader, out var values)
                ? values.SingleOrDefault()
                : null;
            Check(browserResponse.StatusCode == HttpStatusCode.OK && !string.IsNullOrEmpty(issued),
                "Browser request with fingerprint did not receive X-ShiroBot-Device-Token.");
            negotiatedToken = issued!;
        }

        using (var followupRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/logs/sources"))
        {
            followupRequest.Headers.Authorization = new("Bearer", "guard-test");
            followupRequest.Headers.TryAddWithoutValidation(ApiAccessGuard.DeviceTokenHeader, negotiatedToken);
            using var followupResponse = await client.SendAsync(followupRequest);
            Check(followupResponse.StatusCode == HttpStatusCode.OK &&
                  !followupResponse.Headers.Contains(ApiAccessGuard.DeviceTokenHeader),
                "Follow-up browser request with valid device token should not re-issue a token.");
        }
        return;

        async Task Expect(HttpStatusCode status, string? key, string path = "/api/v1/logs/sources")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (key is not null) request.Headers.Authorization = new("Bearer", key);
            using var response = await client.SendAsync(request);
            Check(response.StatusCode == status,
                $"Expected {(int)status} with key '{key}', got {(int)response.StatusCode}: missing keys must not count, wrong keys must.");
        }
    }

    private static async Task VerifyNotificationKindsAsync()
    {
        var adapter = new VerificationAdapter("qq");
        var bot = new BotContext(adapter, ["qq:owner", "offline:other"], [], new WebHostContext("http://127.0.0.1", false));
        var config = new CoreConfig();
        config.Notifications.PluginUpdates = false;
        var notifier = new OwnerNotifier(bot, config);

        await notifier.NotifyAsync("plugin", null, CancellationToken.None, OwnerNotificationKind.PluginUpdate);
        await notifier.NotifyAsync("host", null, CancellationToken.None, OwnerNotificationKind.HostUpdate);
        await notifier.NotifyAsync("general");
        Check(adapter.MessageService.Messages.SequenceEqual(["host", "general"]),
            "A notification kind that is turned off was sent, or another kind was not.");

        var test = await notifier.SendTestAsync();
        Check(test is { Sent: 1, Problem: null } && test.Failures.Single().Contains("offline") &&
              adapter.MessageService.Messages[^1].Contains("测试通知"),
            "The test notification did not reach the loaded owner or did not explain the other.");

        config.OwnerNotifications = false;
        await notifier.NotifyAsync("off", null, CancellationToken.None, OwnerNotificationKind.HostUpdate);
        var refused = await notifier.SendTestAsync();
        Check(!adapter.MessageService.Messages.Contains("off") && refused is { Sent: 0, Problem: not null },
            "The master switch did not stop notifications and the test.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
