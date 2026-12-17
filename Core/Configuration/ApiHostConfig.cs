using System.Security.Cryptography;
using ShiroBot.SDK.Config;

namespace ShiroBot.Configuration;

public class ApiHostConfig
{
    internal static string GenerateToken() => RandomNumberGenerator.GetHexString(64, lowercase: true);

    public const string DefaultListenUrl = "http://127.0.0.1:7001";

    [ConfigField("启用 Dashboard 和外部工具访问主程序的 HTTP API。", Label = "启用 HTTP API")]
    public bool Enable { get; set; } = true;

    [ConfigField("启用宿主内嵌 Dashboard 页面。默认开启；修改后重启宿主生效。关闭后 HTTP API 和插件 Web 路由仍可使用。", Label = "内嵌 Dashboard")]
    public bool EnableDashboard { get; set; } = true;

    [ConfigField("API 服务监听的地址列表，格式 http(s)://主机:端口，例如 http://127.0.0.1:7001；0.0.0.0 允许局域网访问。修改后重启宿主生效。", Label = "监听地址", Type = "array")]
    public string[] ListenUrls { get; set; } = [DefaultListenUrl];

    [ConfigField("API 鉴权令牌，始终启用鉴权；留空时启动自动生成并保存。", Label = "API 密钥", Type = "password")]
    public string Token { get; set; } = string.Empty;

    [ConfigField("反向代理后的外部基础 URL 列表，例如 https://bot.example.com；插件生成链接使用第一个非空地址，空列表使用监听地址。", Label = "外部基础 URL", Type = "array")]
    public string[] PublicBaseUrl { get; set; } = [];

    [ConfigField("同一 IP 多次使用错误的 API 密钥后暂时拒绝它的所有 API 请求，防止暴力猜测密钥；没带密钥的请求不计入。修改即时生效。", Label = "错误密钥封禁", Default = "true")]
    public bool BanEnabled { get; set; } = true;

    [ConfigField("在统计时间内错误多少次后封禁。", Label = "封禁前允许错误次数", Default = "5", Min = 1, Max = 1000)]
    public int BanMaxFailures { get; set; } = 5;

    [ConfigField("统计错误次数的时间窗口（分钟）。", Label = "统计时间（分钟）", Default = "10", Min = 1, Max = 1440)]
    public int BanFindMinutes { get; set; } = 10;

    [ConfigField("封禁持续多久（分钟）。宿主重启后封禁解除；也可在控制台执行 api unban。", Label = "封禁时长（分钟）", Default = "30", Min = 1, Max = 525600)]
    public int BanMinutes { get; set; } = 30;

    [ConfigField("从不封禁的 IP 或网段（CIDR，例如 192.168.1.0/24）。默认包含本机，避免反向代理没传客户端地址时把所有人一起封掉。", Label = "不封禁的地址", Type = "array", Default = "[\"127.0.0.1\", \"::1\"]")]
    public string[] BanIgnore { get; set; } = ["127.0.0.1", "::1"];

    [ConfigField("可信的反向代理地址或网段。请求来自这些地址时，按 X-Forwarded-For 识别真实客户端 IP，用于封禁和登录记录；其他来源的 X-Forwarded-For 会被忽略。", Label = "可信反向代理", Type = "array", Default = "[\"127.0.0.1\", \"::1\"]")]
    public string[] TrustedProxies { get; set; } = ["127.0.0.1", "::1"];

    public string GetPrimaryBaseUrl()
    {
        return PublicBaseUrl.FirstOrDefault(url => !string.IsNullOrWhiteSpace(url))
               ?? ListenUrls.FirstOrDefault(url => !string.IsNullOrWhiteSpace(url)) ?? DefaultListenUrl;
    }

    /// <summary>Dashboard link that signs in with the API token; the Dashboard removes it from the address bar.</summary>
    public string GetDashboardLoginUrl()
    {
        return ToBrowsableUrl(GetPrimaryBaseUrl()).TrimEnd('/') + "/dashboard/" +
               (string.IsNullOrEmpty(Token) ? "" : "?token=" + Uri.EscapeDataString(Token));
    }

    // A wildcard listen address (0.0.0.0 in Docker) is not something a browser can open.
    private static string ToBrowsableUrl(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               uri.Host is "0.0.0.0" or "[::]" or "::" or "+" or "*"
            ? new UriBuilder(uri) { Host = "127.0.0.1" }.Uri.ToString()
            : url;
    }
}
