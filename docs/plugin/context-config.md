# 上下文、配置与日志

宿主在加载插件时注入 `IBotContext`，继承 `PluginBase` 后可以通过 `Context` 使用。

## 上下文能力

| 属性 | 用途 |
| --- | --- |
| `Context.Platform` | 当前实例的平台 ID，由适配器声明 |
| `Context.InstanceId` | 当前适配器运行实例 ID |
| `Context.UseInstance(id)` | 临时选择指定实例，作用域结束后恢复 |
| `Context.AdapterInstance` / `Context.GetAdapterInstances()` | 当前实例与全部运行实例的信息 |
| `Context.Message` | 发送、回复、撤回、查询消息 |
| `Context.Channel` | 群或频道信息与成员管理 |
| `Context.User` | 机器人、用户和好友信息与请求 |
| `Context.GetAdapterExtension<T>()` | 探测平台特有扩展 API |
| `Context.Config` | 插件独立 TOML 配置 |
| `Context.WebHost` | 宿主 HTTP 服务与公开地址 |
| `Context.Updater` | 插件更新能力 |
| `Context.Render` | 可选图片渲染服务 |
| `Context.Services` | 发布、调用其他插件的共享服务；按名称的 JSON 服务不需要共享程序集 |
| `Context.Lifetime` | 生命周期作用域：后台任务、计时器和资源在卸载时自动停止和释放 |
| `Context.Bus` | 插件之间按主题发布和订阅 JSON 事件 |
| `Context.CreateTempDirectory(retention)` | 创建由宿主按保留时长清理的临时目录 |
| `Context.PluginDirectory` | 插件稳定数据目录 |
| `Context.OwnerList` | 宿主所有者身份列表（`UserReference`） |
| `Context.AdminList` | 宿主管理员身份列表（`UserReference`） |

权限判断由 SDK 的 `Context.IsOwner` / `Context.IsAdmin` 接口完成。宿主中 owner 自动拥有 admin 权限：`IsAdmin(id)` 对 `owner_list` 或 `admin_list` 中的账号均返回 `true`，无需将 owner 重复加入 `admin_list`。两份列表热重载后，后续检查使用新配置。`Context.AdminList` 返回显式配置的管理员列表，不包含自动授予权限的 owner。插件应调用 `IsAdmin` 判断权限；`AdminList.Contains` 只检查显式列表。

权限判断：

```csharp
if (!Context.IsAdmin(message.Sender.Id))
{
    await Context.Message.ReplyAsync(message, "权限不足");
    return;
}
```

适配器可以只实现自己支持的服务方法。调用不支持的方法时会抛出 `NotSupportedException`，插件应按需要捕获并提供友好提示。

事件处理期间这些服务绑定来源实例，跨 await 保留。后台发送、自动回复、回复订阅和程序集兼容性见[调用 API](/plugin/apis#适配器实例与后台发送)。平台、账号和实例的区别见[通用 Model](/plugin/models#事件)。

## 插件配置

定义配置类型：

```csharp
using ShiroBot.SDK.Config;

public sealed class HelloConfig
{
    [ConfigField("回复文本", Label = "Ping 回复", Placeholder = "pong")]
    public string ReplyText { get; set; } = "pong";

    [ConfigField("请求超时秒数", Min = 1, Max = 120)]
    public int TimeoutSeconds { get; set; } = 15;

    [ConfigField("是否启用", Type = "boolean")]
    public bool Enabled { get; set; } = true;
}
```

使用 `PluginBase<TConfig>`，由宿主加载配置、保存默认值并管理热更新：

```csharp
[BotPlugin("HelloPlugin")]
public sealed class HelloPlugin : PluginBase<HelloConfig>
{
    protected override Task OnConfigLoadedAsync(
        HelloConfig config, CancellationToken cancellationToken)
    {
        BotLog.Info($"配置已加载，回复文本：{Settings.ReplyText}");
        return Task.CompletedTask;
    }

    protected override Task OnConfigChangedAsync(
        HelloConfig previous, HelloConfig current, CancellationToken cancellationToken)
    {
        BotLog.Info("配置已热更新");
        return Task.CompletedTask;
    }
}
```

业务代码通过 `Settings` 读取当前配置。配置类型可以位于共享项目；宿主沿 `IConfigurableComponent<TConfig>` 读取实际类型的字段元数据，Dashboard 会显示中文名称、说明和分组。

保存账号或群号的 `List<string>` 字段可以声明为选择器，Dashboard 会列出运行中适配器实例的好友或群供搜索选择，仍可手动输入：

```csharp
[ConfigField("允许使用的用户", Label = "用户白名单", Type = "users")]
public List<string> AllowedUsers { get; set; } = [];   // 保存为 实例ID:用户ID，用 UserReference.Parse 读取

[ConfigField("生效的群", Label = "群列表", Type = "groups")]
public List<string> Groups { get; set; } = [];         // 保存为群号
```

列表来自适配器的 `GetFriendsAsync` / `GetChannelsAsync`；不支持的适配器（如 QQ 官方机器人）只能手动输入。

需要自行管理额外配置时，可使用 `Context.Config.Load<T>()`、`Save<T>()` 和 `Watch<T>()`。手动创建的订阅应在卸载时释放；普通配置无需另建监听器。

`Config.Save<T>()` 和首次 `Config.Load<T>()` 生成文件时，会把顶层属性的 `ConfigFieldAttribute` 写到对应 snake_case 键上方。`Label`、`Description`、`Options`、`Min`/`Max` 和 `Placeholder` 会转换为合法 `#` 注释；重复保存不会重复堆叠注释。

只更新一个字段并尽量保留 TOML 注释和格式：

```csharp
Context.Config.SetValue("timeout_seconds", 30);
```

## 数据文件

运行时数据写入插件数据目录：

```csharp
var databasePath = Path.Combine(Context.PluginDirectory, "data.db");
var cacheDirectory = Path.Combine(Context.PluginDirectory, "cache");
Directory.CreateDirectory(cacheDirectory);
```

即使单 DLL 位于 `plugins` 根目录，宿主也会为它提供稳定的 `plugins/<插件 ID>` 数据目录。

插件可在 `Context.PluginDirectory` 下创建并清理 `cache` 子目录，仅存放可重建数据；数据库、订阅和用户配置等持久数据应另行保存。宿主的 `cache/adapters` 仅用于适配器包元数据。

## 日志

```csharp
BotLog.Info("普通信息");
BotLog.Success("操作成功");
BotLog.Warning("可恢复问题");
BotLog.Error("操作失败");
```

宿主会为插件设置日志作用域，日志中心可以按插件 ID 区分来源。避免记录访问令牌、API 密钥和用户隐私数据。

## 回复订阅

发送消息后可以等待用户回复：

```csharp
var sent = await Context.Message.SendGroupMessageAsync(groupId, "请回复 yes");

var subscription = Context.Message.SubscribeReply(
    sent.Reference ?? throw new InvalidOperationException("发送失败，不能订阅回复"),
    "yes",
    TimeSpan.FromMinutes(1),
    async reply =>
    {
        await Context.Message.ReplyAsync(reply, "已确认");
    });
```

默认在匹配一次后自动释放。长期订阅应保存返回值，并在插件卸载时主动 `Dispose()`。

## 身份与消息作用域

`UserReference(InstanceId, UserId)` 用于保存身份。`IsOwner(userId)` / `IsAdmin(userId)` 自动使用当前实例；
后台权限检查可以传 `UserReference`。`OwnerList` / `AdminList` 是带实例的身份列表，Owner 自动继承 Admin。

`ChannelReference(InstanceId, Channel)` 与 `MessageReference(InstanceId, Channel, MessageId)` 可用于后台路由。
成功发送后 `SentMessage.Reference` 携带来源；失败时为 null。入站消息的 `Reference` 同样保留来源。
回复订阅匹配实例、会话类型、会话 ID、所属 GuildId 和消息 ID，不比较显示名称。

```csharp
var sent = await Context.Message.SendMessageAsync(
    new ChannelReference("qq-work", Channel.Group(groupId)),
    [new TextSegment("请回复确认")], cancellationToken);
if (sent.Reference is { } reference)
    Context.Message.SubscribeReply(reference, TimeSpan.FromMinutes(1), HandleReplyAsync);
```

取消继续抛 `OperationCanceledException`。通用发送的适配器失败返回 `IsSuccess = false` 并由宿主记录；
其他扩展操作正常抛异常，批量操作返回逐项结果。文件或 Base64 全量内容不得写入错误日志。

SDK 的 `IMessageService`、`IChannelService`、`IUserService` 异步操作均支持 `CancellationToken`。

宿主的单条消息及历史消息查询会为返回结果补上查询时捕获的实例和平台来源，
因此查询结果也可直接使用 `Reference`、`DeleteMessageAsync(message)` 和 `ReplyAsync(message, ...)`。


## 更新时保护用户文件

宿主更新插件包时，已有 `config.toml` 和插件根目录 `cookies/`、`data/`、`cache/`、`tmp/`、`logs/` 内的文件会保留，不被包内同名文件覆盖。立即更新与重启后应用的暂存更新遵循同一规则。

插件发布包应仅包含程序和必要的静态资源，不要打包空 Cookie 文件。可编辑的 Cookie 可放在配置中，字段使用 `ConfigField(Type = "password")`；配置文件中的值仍为明文。凭据导入应保留原文件；主动清空配置后，不能自动从其他来源恢复凭据，导入状态应保存在持久数据中。

未列入程序安装清单的用户文件不会被覆盖或认领。程序静态资源请放在独立的资源目录，避免使用上述运行数据目录。

## 宿主管理的临时目录

```csharp
var temp = Context.CreateTempDirectory(TimeSpan.FromMinutes(10));
var path = Path.Combine(temp.Path, "video.mp4");
// 下载、渲染或写入到 path，并在 temp.ExpiresAt 前发送。
// 无需插件删除目录或 Dispose；到期由宿主统一清理。
```

每次调用生成独立目录，位于宿主 `cache/plugin-temp`，插件不能通过参数指定其他插件的目录。
保留时长必须大于零，从创建时开始计算；宿主每 30 秒扫描到期目录，文件被占用时后续重试。
Ctrl+C/正常退出时尝试清理；强制终止时遗留的文件，下次启动会在加载插件之前全部清理，未到期也不续存。
清理只针对专用临时区，不影响 `cache/adapters`、Cookie 或插件持久数据。订阅记录、登录凭据等不要保存在临时目录。
临时目录由宿主管理，与适配器的文件上传能力独立。

## 生命周期作用域

计时器、后台循环、`HttpClient` 等资源若未在卸载时停止和释放，旧程序集就无法回收，需要重启宿主。将资源登记到 `Context.Lifetime` 后，宿主会统一清理，无需在 `OnUnloadAsync` 中逐个处理：

```csharp
protected override Task LoadAsync()
{
    var http = Context.Lifetime.Track(new HttpClient());          // 卸载时释放
    Context.Lifetime.SetInterval(TimeSpan.FromMinutes(5), async ct => // 卸载时停止
        await http.GetStringAsync("https://example.com/ping", ct));
    _ = Context.Lifetime.Run(async ct =>                           // 卸载时取消并等待结束
    {
        while (!ct.IsCancellationRequested) await PollAsync(ct);
    });
    return Task.CompletedTask;
}
```

```mermaid
flowchart LR
    S["取消 Lifetime.Stopping，停止接收新调用和事件"]
    S --> D["等待正在处理的事件和调用"]
    D --> W["等待 Run、SetInterval、SetTimeout 结束"]
    W --> U["调用 OnUnloadAsync"]
    U --> R["逆序释放 Track 资源、执行 Defer 回调"]
```

等待后台任务期间 `Context` 仍可用。任务超过卸载超时仍未结束时，插件保持驻留，宿主提示重启。

随配置开关重建的功能可以放进子作用域，关闭时单独释放：`var feature = Context.Lifetime.CreateScope(); … await feature.DisposeAsync();`。

不要直接订阅 `AppDomain`、`Console`、`TaskScheduler` 等静态事件，也不要把插件对象存进宿主或其他插件的静态集合。宿主无法解除这些引用，会导致插件程序集常驻内存。

放在静态字段里的 `HttpClient` 也要在卸载时释放。`SocketsHttpHandler` 的连接池里，空闲的 keep-alive 连接挂在进程级的 socket 引擎上；只要还有一条连接，连接池和它的 `ConnectCallback`、证书校验回调等插件代码就一直可达，插件程序集无法回收。不要指望 `PooledConnectionIdleTimeout` 到期后自己关掉，用 `Context.Lifetime.Track` 登记 handler 或 `HttpClient`，或在 `OnUnloadAsync` 中 `Dispose()`。

用实际消息检查卸载后能否回收：

```sh
dotnet run --project Tests/Verification -- --plugin-unload-check path/to/Plugin.dll 20 --message "要测试的消息"
```

插件加载后会收到这条群消息，运行 20 秒后卸载，并报告程序集是否已释放。

## 插件之间互相调用

插件之间可以按名称提供和调用服务、发布和订阅事件：提供方用 `[PluginContract]` 声明契约，调用方放入提供方的 DLL，SDK 在构建时生成契约代码；运行时不共享程序集，任何一方都可以单独卸载和更新。用法和生命周期见[插件之间互相调用](./interop)。

## 插件目录与热更新

插件配置、数据和资源使用 `Context.PluginDirectory`，它始终指向安装目录。宿主为每次加载创建独立的影子 DLL，`Assembly.Location` 指向影子文件；更新包替换安装目录中的程序文件后，再从新的影子副本加载。

卸载时先停止事件派发、等待调用和插件清理，再请求释放程序集。宿主等待程序集回收后删除旧影子目录。若仍无法删除，会尝试移动到 `plugins/.update/.shadow-cleanup/`，并提示建议重启；文件锁或跨磁盘限制导致移动失败时，保存原路径的待清理记录。下次启动会在加载插件前重试清理，失败记录继续保留。此目录独立于待安装的新版包，不会覆盖配置和数据。
