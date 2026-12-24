# 更新日志

## 1.0.7

### 主要更新

- Dashboard 和命令行支持导出、导入数据。导入前可预览内容，选择清空替换或覆盖合并，并决定是否保留本机 API 配置。确认后重启宿主生效。
- 插件市场支持按适用平台筛选。插件作者可通过 `BotPlugin.Models` 声明平台，例如 `Models = [BotPlatform.QQ, BotPlatform.Telegram]`。依赖型插件可用 `DependencyOnly` 单独分组。
- Dashboard 支持上传宿主更新包，插件页面支持批量操作。登录日志展示完整的 User-Agent，浏览器可保存设备令牌，帮助识别再次登录的设备。

### 修复与改进

- 修复 Windows 控制台重定向输入输出时读取光标位置导致的异常。
- 修复控制台补全与插件加载、卸载同时进行时可能发生的死锁，改进插件热重载和事件优先级处理。
- 保存 TOML 配置时保留带特殊字符的键名，避免重复写入未修改的适配器配置。
- 改进插件原生依赖打包与加载，更新 Tomlyn 至 2.11.6。

### 升级说明

- 宿主、SDK、项目模板和内嵌 Dashboard 同步至 1.0.7。SDK ABI 升至 `1.6.0.0`，QQ、Discord 和 Telegram Model ABI 保持不变。
- 使用新版 SDK 编译的组件需要支持该 ABI 的宿主。请先更新并重启宿主，再更新插件和适配器。

## 1.0.6

- QQ Model 新增可选 `IQPacketApi`，由当前适配器实例使用已登录会话发送原始请求并返回响应。
- QQ Model 新增可选 `IQRawMessageApi`，返回由适配器生成的原始消息调试字符串；协议解析和文本格式由适配器维护，Model 不定义 Proto 类型或 schema。
- API 新增错误密钥 IP 封禁和新设备登录提醒，登录成功、密钥错误及封禁记录独立归入「登录」日志。
- Owner 通知支持按主程序更新、插件更新、适配器更新及新设备登录分别开关，Dashboard 支持发送测试通知。
- Dashboard 插件和适配器页面新增「全部更新」，概览、插件及适配器页面自动刷新宿主状态；适配器市场缓存一天，检查更新时重新获取。
- Dashboard 插件网页同步浅色、深色与系统主题；概览日志改用实时日志流，修复旧接口请求失败；修正测试通知的开关说明。
- 卡片直接按目标 DPI 渲染，改善圆形头像等图像的清晰度；适配器重载只复制加载需要的文件。
- 插件和适配器的 native 依赖改为共用 `cache/native` 缓存，同一个包的同一个版本只下载一次；启动时自动删除已没有组件使用的版本。旧版放在各插件目录 `.shirobot/native` 下的文件在升级后首次启动时删除，需要时重新下载。
- 自动更新插件后如果旧版本程序集未能释放，开启「热更新失败时自动重启」时会在汇总后重启宿主释放内存，关闭时在汇总里提示建议重启；之前只在 Dashboard 提示，不会自动重启。
- 更新通知里的版本号改为更新后实际运行的版本；按插件名找到的是另一份旧文件、而不是新版本时，更新报告失败并指出运行的是哪个文件，不再误报已更新。
- 渲染过自定义 Avalonia 控件的插件卸载后，宿主会从 Avalonia 的全局属性注册表和元数据缓存中移除插件的类型和插件注册的属性，旧程序集不再因此常驻内存，热更新后不必为此重启宿主。
- QQ Model ABI 升至 `1.4.0.0`，SDK ABI 保持 `1.5.0.0`。使用新接口的适配器与插件需要 1.0.6 宿主。

## 1.0.5

对比 1.0.4。

### 主要更新

- 宿主和 Dashboard 同步为 1.0.5；QQ Model ABI 升至 `1.2.0.0`，SDK ABI 与 Discord、Telegram Model ABI 不变。
- `IQSystemApi` 新增 `GetOnlineClientsAsync` 和 `QOnlineClient`，用于获取当前账号在其他设备上的登录（客户端 ID、设备名称、设备类型）。目前的 QQ 适配器还没有实现，调用会抛出 `NotSupportedException`。
- `IQMessageApi` 新增 `ForwardSingleMessageAsync`，把一条已有消息单独转发给好友或群（不是合并转发），返回新消息的 ID；新增气泡视频消息段 `QIncomingBubbleVideo` / `QOutgoingBubbleVideo`，字段与普通视频相同；`IQFileApi` 新增 `ForwardGroupFileToGroupAsync` 和 `ForwardGroupFileToFriendAsync`，把群文件转发到其他群或好友，可选是否发出文件消息；新增闪传：`IQFileApi` 的 `UploadFlashFilesAsync`、`DownloadFlashFilesAsync`、`GetFlashFileSetAsync`、`ReshareFlashFilesAsync`，收到的闪传消息段 `QIncomingFlashFile`，以及上传、下载进度事件 `QFlashFileTransfer`（Kind `flash_file_transfer`）。目前的 QQ 适配器都还没有实现。
- 消息触发前缀可以设置多个，带上任意一个即可触发；同时能匹配多个时取最长的。Dashboard 中以标签形式编辑，配置文件里仍是用空格分隔的一个字符串。
- 设置了全局前缀就要求前缀，去掉了单独的「要求前缀」开关；带前缀的消息去掉前缀后再交给插件，命令、整条消息监听和插件自己的解析看到的是同一段文本。
- 插件单独设为「要求前缀」后，没带前缀也没有 @ 机器人的消息一律不交给它，链接解析这类自动触发也不例外；跟随全局时只有命令要求前缀，自动触发照常工作。
- 自动更新先更新宿主，重启后再更新插件和适配器，最后给 Owner 发一条汇总，附上宿主这个版本的更新日志；需要重启才生效的插件和适配器更新，在重启后（包括手动重启）汇报结果。
- Dashboard 关于页可以展开查看宿主更新日志；宿主更新后第一次打开 Dashboard 会弹出一次这个版本的更新内容。
- 插件页和适配器页的自动更新卡片加入「检查更新」，显示可更新数量和上次检查时间。
- 启动适配器实例时自动启用它所属的适配器包，Dashboard 不再单独显示适配器包开关。
- 保存 API 监听地址和外部基础 URL 时校验格式，无效地址会被拒绝并指出是哪一个；`config.toml` 里写错的监听地址在启动时跳过并给出警告，不再导致宿主无法启动。API 设置项改为中文名称。
- Dashboard 手机布局改为悬浮底栏，向下滚动时隐藏顶栏；通过 `?token=` 链接登录后可以选择记住密钥；同一个后端地址可以用不同名称重复添加；切换后端时有过渡动画。

### 修复

- 更新已禁用的插件时原地替换并保持禁用，不再被重新启用。
- Dashboard 从「发现」切回「已安装」时，选中高亮不再停在旧位置；中等宽度下左侧导航不再随页面滚走；窗口较矮时侧栏按钮不再错位，也不再同时出现两个高亮。
- Dashboard 日志视图在快速滚动和跳转时保持跟随最新日志；插件分类筛选换行时每个分类各占一块。

### 升级说明

- 之前设置了全局前缀但没有打开「要求前缀」的，升级后会开始要求前缀。不需要前缀的话清空全局前缀，或把个别插件设为「不要求前缀」。
- 已单独设为「要求前缀」的插件，升级后没有前缀的消息不再进入它的整条消息监听和自定义判断（例如 MyParser、GitHubView 的链接解析）。希望它们照常自动触发，请改回「跟随全局」。
- 前缀按空格分隔，原来中间带空格的前缀（如 `hey bot`）会被当作两个前缀。
- QQ Model ABI 升至 `1.2.0.0`，只新增带默认实现的成员，按 `1.1.0.0` 编译的插件和适配器无需重新构建；用到这些新增成员（在线客户端、单条转发、群文件转发、气泡视频段、闪传）的组件需要 1.0.5 及以上的宿主。

## 1.0.4

对比 1.0.3。

### 主要更新

- 宿主、SDK、模板和 Dashboard 同步为 1.0.4。
- SDK ABI 升至 `1.5.0.0`，补齐多个平台都有、此前只能按平台分别调用的操作：`IMessageService` 新增编辑消息 `EditMessageAsync`、批量删除 `DeleteMessagesAsync`、置顶 `PinMessageAsync` / `UnpinMessageAsync` 和输入状态 `SendTypingAsync`，`IChannelService` 新增封禁 `BanMemberAsync` / `UnbanMemberAsync`；`IMessageContext` 提供按 `MessageReference` / `ChannelReference` 路由到来源实例的重载。新增通用事件 `MessageEditedEvent`，字段与 `MessageEvent` 相同，编辑不会再次触发命令。适配器未实现时调用抛出 `NotSupportedException`。
- 扩展 `ShiroBot.Model.Telegram`：会话、成员与权限、管理员权限、话题、邀请链接、机器人命令等实体；投票、位置、地点、联系人、骰子、贴纸、相册、发票等原生内容；内联键盘、自定义键盘、强制回复；inline 模式结果与回调提示。
- 新增可选扩展接口 `ITelegramClientApi`（账号类型、传输方式、文件上限、自身资料）、`ITelegramChatApi`、`ITelegramMessageApi`，以及仅机器人可用的 `ITelegramInlineApi`、`ITelegramPaymentApi`、`ITelegramBotProfileApi` 和只使用 System.Text.Json 类型的 `ITelegramBotApi`（Bot API 原始调用），插件无需引用适配器程序集即可调用任意 Bot API 方法。
- Telegram 与 Discord Model 都支持机器人和用户账号两种适配器：新增仅用户账号的接口 `ITelegramAccountApi`、`IDiscordAccountApi`；Telegram 会话 ID 统一为 Bot API 格式，`TelegramChatIds` 负责与 MTProto peer 互转，原始 JSON 通过 `JsonFormat` 说明结构。
- 新增 Telegram 事件负载和 `TelegramEventKinds`：成员与机器人状态变化、入群申请、inline 查询、投票、付款确认、收货查询和助力；`TelegramMessage` 提供消息原生资料，`TelegramSegmentKinds` 约定位置、投票、付款等入站内容的 `RawSegment`。
- `TelegramUser` 新增 `LanguageCode` 与 `IsPremium`。
- 扩展 `ShiroBot.Model.QQ`：群黑名单、机器人在群内的状态和更丰富的群资料；用户资料新增头像、`UnionId` 与主动消息开关；QQ 官方图片素材接口；两种 QQ 异常共用 `QPlatformException` 基类。仅为 QQPlatform 0.5.0 新增、与现有契约重复的类型改为复用已有契约（用户资料走 `IQSystemApi`，图文卡片使用 SDK 的 `CardSegment`）。
- 扩展 `ShiroBot.Model.Discord`：服务器、频道、角色、成员、权限位、表情、邀请、封禁等实体；Embed、按钮、下拉菜单、文本输入、投票、附件、允许提及等原生消息内容；交互详情、应用命令定义与弹窗。
- 新增可选扩展接口 `IDiscordClientApi`（账号类型、自身资料、在线状态）、`IDiscordGuildApi`、`IDiscordMessageApi`、仅机器人的 `IDiscordInteractionApi`、仅用户账号的 `IDiscordAccountApi`，以及只使用 System.Text.Json 类型的 `IDiscordRawApi`（任意 REST 路由、Gateway 指令和原始 Dispatch）。
- 新增 Discord 事件负载和 `DiscordEventKinds`：服务器、频道与子区、成员、角色、封禁、语音状态、输入、Reaction 清除、投票和邀请；`DiscordMessage` 提供消息原生资料，`DiscordSegmentKinds` 约定 Embed、贴纸、投票和组件的 `RawSegment`。`DiscordUser` 新增 `AvatarUrl`。
- 容器镜像改为自带运行时的单文件主程序（linux-musl self-contained），基础镜像换成只含系统依赖的 `runtime-deps:11.0-alpine`。在 Dashboard 中更新主程序时下载同样的自包含包，新版本即使需要更新的 .NET 运行时也能直接更新，不必等新镜像。
- 插件和适配器模板的发布工作流改用 `actions/setup-dotnet@v6.0.0`：v4 不接受 `latest`，用模板生成的项目在还原前就会失败。已有项目可照此修改 `.github/workflows/release.yml`。
- Avalonia 相关依赖升级至 `12.2.0`。
- 文档新增 Telegram 与 Discord 的 C# 接口参考与类型参考，按通用接口、机器人接口、用户账号接口分组，结构与 QQ Model 相同；由 `scripts/generate_model_reference.py` 从源码生成。

### 修复

- 插件更新后新版本加载失败时自动还原并重新加载旧版本，不再留下无法启动也无法再更新的插件；没有文件清单的安装也会替换 deps.json、原生库和嵌套程序集。
- `OnUnload` 抛出异常的插件立即删除文件，只有卸载超时才推迟到下次启动；被其他已加载插件依赖的插件拒绝删除；更新接口接受加载失败的已安装插件。
- 记录为待删除的插件或适配器不再被列出、按名称或路径解析、启动扫描、文件监听或手动加载重新带回；更新回滚触发的删除事件不再卸载刚还原的插件。
- 删除适配器包或实例不再依赖 `StopAsync` 成功，仍被占用的文件在下次启动时清理，损坏的包也能删除；文件监听只重载 DLL 真正变化的适配器，不再在宿主自身安装、删除后重启全部适配器。
- 组件用反射序列化过自己的类型后，System.Text.Json 的进程级缓存会一直持有其程序集，导致卸载等不到回收；卸载时清理这些缓存。
- 自动更新中请求超时被当作取消，剩余插件、适配器和宿主的更新被静默跳过；现在 GitHub API 请求 30 秒超时并给出可读错误，限流会单独说明。
- API 端点抛出异常时返回 JSON 错误并写入宿主日志，不再只回空的 500；携带 API Key 的调用方能看到具体原因。
- 在 Dashboard 保存插件路由、触发前缀或前缀模式时，含点号或引号的插件 ID 不再被当作配置路径拆开，配置会写到正确的插件下。

### 升级说明

- 容器用户需要拉取一次新镜像（`docker compose -f container/compose.yaml pull && docker compose -f container/compose.yaml up -d`）切换到自包含主程序，之后可以在 Dashboard 中更新。旧镜像在面板里更新时仍下载不带运行时的包。
- SDK ABI 升至 `1.5.0.0`，QQ、Discord、Telegram Model ABI 均升至 `1.1.0.0`；都只新增成员，新增的服务成员带默认实现，按 `1.4.0.0` / `1.0.0.0` 编译的插件和适配器无需重新构建。
- 引用 SDK 1.5 新成员或新增 QQ、Discord、Telegram 类型的组件需要 1.0.4 及以上的宿主；只使用原有成员的组件不受影响。

## 1.0.3

对比 1.0.2。宿主、SDK、模板和内嵌 Dashboard 同步为 1.0.3。

### 主要更新

- 宿主、SDK、模板和 Dashboard 同步为 1.0.3，构建与运行目标升级为 .NET 11；适配器卸载调整异步栈引用释放，改善热重载时的程序集回收。
- 宿主先完成 HTTP 监听，再逐个启动适配器并加载插件；端口占用时提前退出，避免适配器登录后才报宿主启动失败。
- 适配器支持 Dashboard 组件页面、沙箱网页和自定义操作按钮；页面按实例隔离，随启动、停止和重载注册与释放。控制台 `adapter actions` / `adapter action` 支持逐词补全实例和操作 ID。
- 日志流由 WebSocket 迁移到 SSE，支持心跳和自动重连；服务端批量推送、前端约每 16 毫秒合并更新，减少日志突发时的开销。
- 新增本地日志文件，默认开启并保留 3 个自然日。文件缓冲每 250 毫秒刷新，历史扫描移到日志发布锁外；慢客户端使用有界队列和发送超时。
- 新增全局和按插件设置的消息触发前缀，支持插件声明默认前缀；命令、原始监听、@ 机器人和优先级处理按路由语义执行。
- 改善 Docker、Podman、systemd、沙箱与直接运行环境识别，避免继承的 systemd 环境变量造成误判；修复重命名主程序后的自更新。
- 插件安装和更新前按实际 SDK / Model ABI 检查兼容性；规范 HTTP 服务与路由模块的依赖注入和启动失败清理。
- 发布 ZIP 使用可复现打包并提高压缩率；更新稳定版依赖，渲染字体缓存空闲后释放。

### 升级说明

- 非自包含版本需安装 ASP.NET Core 11 Runtime，推荐最新的 11.0.x 补丁；自包含版本自带运行时。开发插件或适配器需使用 .NET SDK 11。
- SDK ABI 仍为 `1.4.0.0`，QQ、Discord、Telegram Model ABI 仍为 `1.0.0.0`；宿主继续按组件实际引用的程序集检查兼容性。
- 日志接口 `/api/v1/logs/stream` 改为 SSE，旧的 WebSocket 日志客户端需迁移；请同步升级 Dashboard。宿主发布包已内嵌对应前端。
- 文件日志使用缓冲，异常退出可能丢失尚未刷新的记录；读取历史、关闭日志和正常释放日志服务时会刷新缓冲。
- Docker 用户升级到 .NET 11 镜像需执行 `docker compose -f container/compose.yaml pull && docker compose -f container/compose.yaml up -d`。


## 1.0.2

对比 1.0.1。宿主、`ShiroBot.SDK` / `ShiroBot.Templates` 包和内嵌 Dashboard 均为 1.0.2；SDK ABI 为 `1.4.0.0`，包含下述 typed 服务移除这一破坏性变更，QQ、Discord、Telegram Model ABI 仍为 `1.0.0.0`。

### 破坏性变更

- 移除 `IPluginServices.RegisterSingleton<TService>()`、`GetService<TService>()`、`GetRequiredService<TService>()`，并移除 `IServiceProvider` 基接口；插件互调不再共享运行时服务对象。
- 使用上述 typed 服务的插件需要迁移到按名称调用的 JSON 服务或 SDK 生成的契约，并重新构建。这是二进制破坏性变更，仅升级宿主不能继续使用依赖这些成员的 DLL。
- 插件 Dashboard 使用 `Context.Dashboard.AddPage(...)` 和 `Ui` 组件树注册页面；测试过未发布的 `IPluginDashboardProvider` 或 route-backed 标签页方案的插件需适配当前契约。

### 新功能

#### 插件与适配器生命周期

- `IBotContext.Lifetime` 统一管理后台任务、循环、定时器和可释放资源；插件卸载时由宿主取消并收尾。
- 实现 `ILifetimeAwareAdapter` 的适配器在每次启动时获得新的作用域，实例停止或配置重启时清理该次启动登记的资源。

#### 插件互调与事件总线

- `Context.Services.Provide` / `CallAsync` 按服务名交换 JSON；`Find` 可按前缀发现带描述的服务，`IsAvailable` 检查可用性。
- `Context.Bus` 发布与订阅插件事件；服务和订阅随提供实例的生命周期注销。提供方与调用方可独立卸载、更新和重新加载。
- 参数、返回值、描述和事件负载经过 JSON 字节边界，不在插件间共享服务对象或程序集。

#### SDK 契约与 JSON 源生成器

- `[PluginContract]` 声明服务与事件契约；调用方将提供方 DLL 放入 `contracts/`，SDK 自动读取并生成本地契约类型及调用代码，DLL 仅作构建输入。
- `[PluginJson]` 生成消息类型的 JSON 读写与 Schema；生成器随 `ShiroBot.SDK` NuGet 包分发，无需单独安装契约程序集。
- 提供单服务、服务族、强类型事件和描述读取封装；生成的 JSON 读写保留字段默认值并处理枚举名称。

#### 插件 Dashboard 组件页面

- 插件通过 `Context.Dashboard.AddPage(...)` 返回 `Ui` 组件树，支持表格、图片网格、列表、统计、筛选、分页、标签页、按钮和表单。
- 表单可逐字段声明或按 record 生成；宿主在执行操作前检查组件、条目、字段类型和约束。页面随插件卸载注销。
- 上传和图片读取统一通过宿主 Bearer 鉴权 API，按声明检查 MIME 与文件大小，单文件上限 20 MB。插件无需公开网页路由，Dashboard 不执行插件的 HTML 或脚本。
- 页面位于配置窗口独立的“插件页面”区块，配置、插件页面和路由/监听分区显示，页面操作不依赖配置保存按钮。

#### 插件 Dashboard 自定义网页

- `DashboardWebPage.RequestAsync` 提供页面内通用 HTTP 入口，支持 JSON、文本、multipart 和二进制请求，返回业务状态码、响应头、文件流及 Range 响应。网页使用 `request(path, init)`，响应按需分块传输，支持取消和卸载清理。

- 新增 `AddWebPage` 与 `DashboardWebPage`，从插件 DLL 的嵌入资源加载自包含 HTML。
- Dashboard 使用独立来源的沙箱 iframe，通过页面专用桥接调用处理函数和读取资源；所有请求经宿主 Bearer 鉴权，API 密钥保留在父页面。
- 资源路径、请求与响应大小受限；页面刷新和插件卸载会取消请求。提供可运行示例及集成测试。
- `DashboardWebJson` 用 `[PluginJson]` 生成的读写代码或 `JsonNode` 读写请求和响应，不经过反射，插件可以正常热重载；宿主每次请求为插件新建 ASP.NET JSON 选项，`ReadFromJsonAsync`、`Results.Json` 不再让插件程序集一直无法释放。
- `Confirmations` 声明需要确认的操作，由 Dashboard 在网页之外弹出确认框，网页脚本无法跳过；`StrictDom` 启用 Trusted Types，阻止字符串写入 HTML 注入点。桥接脚本启动后移除自身，网页脚本读不到会话 nonce。

#### Docker 中直接更新主程序

- 镜像改为使用与 Release 相同的 `linux-musl` 不自带运行时单文件主程序，Dashboard「关于」页的主程序更新在 Docker 中也可使用。
- 新版本先下载到数据目录的 `host/`（默认 `/data/host`），在当前容器中执行 `--self-check` 试运行，能正常启动才会安装并重启。需要新的 .NET 运行时或系统依赖时不会替换，并提示执行 `docker compose -f container/compose.yaml pull && docker compose -f container/compose.yaml up -d`。
- 容器启动时比较镜像与 `host/` 中的版本：面板更新的版本更新且能运行时使用它，否则删除 `host/` 并使用镜像版本，因此拉取更新的镜像总是生效。
- 非 Docker 环境的主程序更新同样先试运行再替换，新版本无法在当前运行时启动时不会替换。

#### 每日自动更新

- 插件、适配器和主程序分别开关（`auto_update_plugins`、`auto_update_adapters`、`auto_update_host`），默认关闭；执行时间 `auto_update_time` 默认 `02:00`，使用宿主本地时区。
- 插件按其 GitHub 仓库更新；适配器按适配器市场更新，跳过预发布版本并校验 SHA-256；主程序更新流程与 Dashboard 相同。
- 插件或适配器无法热替换时新版本会暂存，`auto_update_restart_on_pending`（默认开启）会在更新结束后自动重启宿主完成替换。
- 每天只执行一次，执行日期记录在 `cache/auto-update-last-run`，更新导致的重启不会当天再次执行；到点后一小时内宿主未运行时当天跳过。单个项目失败不影响其他项目。

#### Owner 通知

- 新增 `owner_notifications`（默认开启），私聊 `owner_list` 中已加载实例的 Owner：自动更新的结果、失败、无法热替换、自动重启，以及主程序需要手动更新镜像等情况。没有更新时不发送；主程序更新前先发送通知再重启。
- 待确认的更新（控制台 `update`、`plugin update` 或插件通过 `IUpdater` 请求）可直接引用回复「确认」或「取消」，24 小时内有效，不再需要输入控制台命令。只接受 Owner 的回复，任意一位 Owner 处理后其他 Owner 的同一条通知随之失效，同一个更新不会执行两次。控制台的 `update confirm|cancel`（主程序）和 `plugin update confirm|cancel`（插件）仍可使用。

#### 插件优先级

- 插件按优先级接收事件：数字越小越先收到，相同数字并发执行。插件在 `[BotPlugin(Priority = …)]` 中声明，未声明时为 `2`，旧插件无需重新编译，行为与之前相同。
- 事件被处理后，数字更大的插件不再收到：命令（`MapExact`、`MapPrefix`、带条件的 `MapWhen`、@、回复）匹配时自动标记，插件也可调用 `MarkHandled()`；无条件的 `MapAll` 不标记。把 AI 聊天等兜底插件设为更大的数字，私聊命令就不会同时触发 AI 回复。
- 被回复订阅接收的引用回复（如 Owner 确认更新）按优先级 2 视为已处理，兜底插件不再收到。
- 一个优先级超过 5 秒未处理完时记录警告，并继续分发给后面的优先级。
- Owner 可在 Dashboard 插件配置的「路由」页或 `plugin_routes.priorities` 中按插件覆盖优先级，可恢复插件默认；插件详情显示已加载插件的优先级。

#### 控制台命令按对象分组

- 命令改为 `plugin list|market|install|load|unload|update|actions|action` 和 `adapter list|market|install|create|start|stop|reload|config|remove`；`update` 只负责主程序，插件更新改为 `plugin update`。
- `plugin install <市场 ID>`、`adapter install <市场 ID>` 从市场安装，`plugin market`、`adapter market` 浏览市场，`plugin refresh`、`adapter refresh` 重新拉取；补全会列出市场中未安装或可更新的条目。
- 旧命令 `plugins`、`load`、`unload`、`actions`、`action`、`adapters` 和 `help` 已移除，输入时提示新写法；输入 `/` 列出全部命令。
- 控制台、Dashboard 和自动更新共用同一套插件与适配器安装、更新流程。

#### 控制台命令补全菜单

- 输入时浮出匹配的命令及参数（插件、插件操作、适配器实例、待确认更新等）和说明，盖在日志上方而不移动输入行，关闭后恢复被盖住的日志；↑↓ 选择，回车补全为选中项、再按回车执行，Tab 补全并在后面还有参数时加空格，Esc 收起。命令前可以加 `/`，只输入 `/` 列出全部命令。
- 新增控制台命令 `dashboard`：在默认浏览器中打开 Dashboard 并自动登录。

#### 插件操作详细结果

- `PluginActionResult` 新增可选的 `Details` 与 `Title`。设置后，Dashboard 在屏幕中间弹出对话框显示详细结果，控制台在输入行上方浮出提示（Esc 关闭）；没有 `Details` 的操作仍使用简短提示。
- Dashboard 和控制台共用同一套插件操作查找与执行逻辑。操作抛出异常时两边都显示异常原因，不再只提示“插件操作执行失败”；控制台中出错的命令不会再让控制台停止响应。

#### 在 Dashboard 中选择好友和群

- Owner、Admin 列表和插件路由群组改为选择器：列出运行中适配器实例的好友或群，按名称搜索，保存的仍是 `实例ID:用户ID` 或群号；不支持读取列表的适配器会标出，仍可手动输入。
- 插件配置的 `List<string>` 字段可声明 `ConfigField(Type = "users")` 或 `Type = "groups"` 使用同一个选择器。
- 新增 `GET /api/v1/directory/users|groups`，按实例返回好友或群，缓存 1 分钟，`?refresh=1` 重新读取。

#### 插件读取宿主状态

- `IBotContext.GetHostStatus()` 返回与 Dashboard 概览相同的信息：宿主版本与 SDK ABI、启动时间与运行时长、运行方式、操作系统、架构、.NET 运行时、镜像标签、构建时间、工作集与托管堆内存、处理器数、插件与 Model 数量、消息总数、每 2 小时的消息频率以及健康状态。

#### 插件监听展示

- 插件配置新增「监听」分区，按群聊和私聊、群聊、私聊、事件分组显示插件注册的命令、前缀、@、@全体成员、回复、自定义条件、通用事件和平台事件。
- SDK 的路由记录监听条件：`MapMention`（含指定用户）、`MapMentionAll`、`MapReply`、`MapAll` 与 `MapWhen` 可以区分，`Events.MapPlatform` 记录 Kind。`MapWhen` 新增带说明文字的重载，用于在 Dashboard 中描述自定义条件。
- 旧 SDK 编译的插件无需重新编译即可显示具体的监听类型；只有未提供说明的 `MapWhen` 显示为“自定义条件”。

#### 直接编辑 config.toml

- 完整配置页右上角可切换为「编辑 config.toml」，直接编辑插件或适配器配置文件的全部内容，包括表单中没有的字段。
- 保存前校验 TOML 格式，格式错误不会写入并显示出错位置；保存后立即应用。打开编辑器后文件被其他地方修改时拒绝保存，避免覆盖。
- 插件编辑整个文件并保留注释；多实例适配器只编辑当前实例的配置表，保存后不保留注释。
- 只有声明了配置模型或已有 config.toml 的插件和适配器才提供该模式，没有配置的组件不会被写入新的配置文件。

#### 一键登录 Dashboard

- 启动日志和控制台 `api` 命令打印带 `?token=` 的 Dashboard 链接，打开即可直接登录；登录后 Dashboard 从地址栏和浏览历史中移除密钥。
- 监听地址为 `0.0.0.0` 等通配地址时，链接改用 `127.0.0.1`，以便浏览器直接打开。

#### Docker 宿主机上的协议端

- 设置 `SHIROBOT_DATA_DIR` 并以相同路径挂载宿主目录后，配置、适配器、插件、缓存和插件临时文件都放在该目录，插件交给协议端的文件路径在宿主机上可以直接访问。`container/compose.yaml` 中有注释示例。

### 改进

- 适配器包和实例列表新增 `models`，从适配器 DLL 实际引用的 `ShiroBot.Model.*` 读取所属聊天平台（如 `QQ`、`Discord`、`Telegram`），供 Dashboard 区分聊天平台与协议名称（如 Milky、OneBot）；无法读取时返回空列表。
- Owner、Admin 列表忽略空白项，去除实例 ID 和用户 ID 两端的空格并合并重复项；实例 ID 按不区分大小写去重，避免重复发送 Owner 通知。通过 Dashboard 保存时统一为 `实例ID:用户ID` 格式。
- Avalonia 相关依赖统一升级至 `12.1.4`，ILRepack 升级至 `2.0.48`。
- 组件加载兼容性改为只按 DLL 实际引用的 SDK / Model ABI 判断，不再检查组件声明的 API 版本范围；重载时刷新插件和适配器元数据。
- 主页的“最近错误”在 1 小时后自动消失，不再一直显示异常状态直到重启。
- 回复订阅到期后主动释放回调及其捕获的数据，注销所属插件时同样释放，改善文件查询等功能的持续内存占用。
- 限制 Dashboard 慢日志客户端的缓存队列，避免日志持续堆积；直接输出 UTF-8 JSON，减少临时字符串。
- Avalonia 应用、主题和字体初始化延迟至首次渲染，同时保留渲染前的图片解码能力，降低启动内存。
- Dashboard 插件市场按发布 DLL 的 ABI 显示兼容要求，不再显示旧的 API 版本声明。
- 宿主目录可通过 `SHIROBOT_HOME` 指定，与主程序文件所在位置无关。

### 修复

- 插件互调的服务和事件订阅按运行实例清理，超时卸载实例的延迟清理不会注销同 ID 替换实例的注册。
- 对服务描述、参数、事件和返回值检查 UTF-8 JSON；提供方返回无效数据时报告 `PluginServiceException`，正在卸载的提供方不再报告为可用。
- 插件生成的 JSON codec 不为不可回收的宿主或 SDK 类型留下静态注册，避免阻止插件卸载；枚举读写正确处理含下划线的名称。
- 核心配置和适配器接口的错误响应补充可读的 `message`，Dashboard 可显示具体失败原因；权限条目格式错误时指出出错条目和要求的 `实例ID:用户ID` 格式，核心配置错误保留 `msg` 兼容旧版 Dashboard。
- 模板的 `dev.ps1` 在 macOS 和 Linux 上下载对应平台的主程序，并恢复可执行权限。

### 新增配置

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `owner_notifications` | `true` | 私聊推送重要信息给 Owner |
| `auto_update_plugins` | `false` | 每天自动更新插件 |
| `auto_update_adapters` | `false` | 每天自动更新适配器包 |
| `auto_update_host` | `false` | 每天自动更新主程序 |
| `auto_update_time` | `"02:00"` | 自动更新时间，`HH:mm`，宿主本地时区 |
| `auto_update_restart_on_pending` | `true` | 有插件或适配器无法热替换时自动重启宿主 |

以上设置均可在 Dashboard 配置中心修改，保存后立即生效。另新增 `[plugin_routes.priorities]`，按插件 ID 覆盖插件优先级，在 Dashboard 插件路由中修改。

### SDK 接口（ABI 1.4.0.0）

- `IBotContext.Lifetime`、`IPluginLifetime`、`ILifetimeAwareAdapter`，以及插件事件总线 `IBotContext.Bus`。
- 按名称调用的 `IPluginServices`、UTF-8 JSON 服务与事件边界、服务发现及描述。
- `[PluginContract]`、`[PluginJson]`、生成的服务/事件调用代码和 JSON Schema。
- `IBotContext.Dashboard`、`IPluginDashboard`、`DashboardContext`、`DashboardResult`、`Ui` 组件和表单。
- `IBotContext.GetHostStatus()`，以及 `HostStatus`、`HostRuntimeInfo`、`MessageFrequencyBucket`。
- `MessageRouteDescriptor.Condition` / `ConditionArgument` / `Description`，`MessageRouteCondition` 枚举。
- `EventRouteDescriptor`、`EventRouter.Routes`、`PluginBase.GetEventRoutes()`。
- `CommandRouter.MapWhen`、`AllMapCommands.MapWhen`、`EventRouter.MapWhen` 的带说明文字重载。
- `PluginActionResult.Details` / `Title`。
- `BotPluginAttribute.Priority` 与 `BotPluginAttribute.DefaultPriority`，`BotEventHandling.MarkHandled()` / `IsHandled()` 扩展方法。

### HTTP API

- 插件页面统一使用 `GET /api/v1/plugins/{id}/pages`、`POST /api/v1/plugins/{id}/pages/{page}/render`、`POST .../events`、`POST .../upload` 和 `GET .../files`；全部要求 Bearer 鉴权。
- `GET /api/v1/adapter-packages` 和 `GET /api/v1/adapters` 的列表项新增 `models` 字符串数组，表示适配器引用的聊天平台 Model。
- 新增 `GET /api/v1/directory/users` 与 `GET /api/v1/directory/groups`，返回各运行中实例的好友或群列表（`entries`）以及无法读取的实例和原因（`unavailable`）；缓存 1 分钟，`?refresh=1` 强制重新读取。
- `GET /api/v1/plugins/{id}` 新增 `listeners` 字段，插件未加载时为 `null`。
- 插件配置响应的 `routes` 新增 `priority`、`priority_configured`、`declared_priority`；`PATCH` 的 `routes.priority` 设置覆盖值，`null` 恢复插件默认，只含 `priority` 时不改动群路由。`GET /api/v1/plugins/list` 中已加载插件新增 `priority`。
- 新增 `GET` / `PUT /api/v1/plugins/{id}/config/raw` 与 `/api/v1/adapters/{id}/config/raw`，读写完整 `config.toml`；`PUT` 携带读取时的 `revision`，文件已变化时返回 `409 config_changed`，格式错误返回 `400 invalid_toml`，组件没有配置时返回 `400 no_config`。插件和适配器配置的 `GET` 响应新增 `raw_config`，表示是否可以编辑 config.toml。
- 核心配置 `GET` / `PATCH /api/v1/config` 支持上述新增配置项。

### 升级说明

- 使用已移除 typed 服务 API 的插件必须迁移并重新构建；使用生命周期、JSON 互调、生成契约或 Dashboard 组件页面的组件需要本次宿主与 SDK。其他组件仍按其实际 SDK / Model 引用检查，并应验证运行行为。
- Docker 用户需要手动执行一次 `docker compose -f container/compose.yaml pull && docker compose -f container/compose.yaml up -d` 升级到 1.0.2，之后可以在 Dashboard 中更新主程序。
- 容器默认使用 UTC 时区，自动更新时间也按 UTC 计算；需要本地时间时在 `container/compose.yaml` 中设置 `TZ`，例如 `TZ: Asia/Shanghai`。
- `rebuild-container` 工作流只能重建 1.0.2 及之后的版本：更早版本的构建产物仍是多文件结构，与新的镜像构建方式不兼容。
- 使用非自包含版时需安装 ASP.NET Core 10 Runtime，补丁版本不得低于发布产物要求；建议安装最新的 10.0.x 补丁。
