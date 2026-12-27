# 运行与维护

## 控制台命令

命令按操作对象分组。输入时，匹配的命令及其参数会连同说明浮在输入行上方，一次补全一个词：先是命令，空格后是子命令，再是插件、适配器实例或市场 ID。↑↓ 选择，回车补全为选中项、再按一次回车执行，Tab 补全并在后面还有参数时加空格，Esc 收起；没有匹配时 ↑↓ 仍是历史命令。命令前可以加 `/`，只输入 `/` 会列出全部命令。

| 命令 | 说明 |
| --- | --- |
| `plugin list` | 显示已加载插件、程序集文件大小和宿主进程工作集 |
| `plugin market` | 浏览插件市场，标出已安装和可更新的插件 |
| `plugin refresh` | 跳过 24 小时缓存，重新拉取插件市场 |
| `plugin install <市场 ID>` | 从插件市场安装插件并加载；已安装时更新到市场版本 |
| `plugin load <插件名或路径>` / `plugin unload <插件 ID>` | 热加载、热卸载插件 |
| `plugin update` | 检查已加载插件的更新；`plugin update confirm\|cancel <ID>` 执行或取消 |
| `plugin actions` / `plugin action <插件 ID> <操作 ID>` | 列出、执行插件注册的操作 |
| `adapter list` / `adapter market` | 显示已安装的适配器实例、浏览适配器市场 |
| `adapter refresh` | 跳过 24 小时缓存，重新拉取适配器市场 |
| `adapter install <市场 ID>` | 从适配器市场安装适配器包；之后用 `adapter create` 创建实例 |
| `adapter create <包 ID> <实例 ID>` | 创建停用的实例，编辑配置后启动 |
| `adapter start\|stop\|reload\|config\|remove <实例 ID>` | 启动、停止、重载实例，显示其配置路径或删除实例 |
| `update` | 检查主程序更新；`update confirm\|cancel <ID>` 执行或取消 |
| `dashboard` | 在默认浏览器中打开 Dashboard 并自动登录；无法打开浏览器时（服务器、容器）输出登录链接 |
| `restart` | 启动替代进程并退出当前进程 |
| `api` | 显示或设置 API 鉴权信息 |
| `path` | 打开程序目录 |
| `log` | 开关普通日志输出 |
| `clear` | 清空控制台 |
| `exit` / `quit` | 正常退出 |

进程退出时停止宿主 HTTP 服务、适配器和 Avalonia dispatcher；插件不会逐个热卸载，其程序集和剩余资源由操作系统回收。

以上命令从交互式控制台输入。`disable_console_input = true` 或 `--no-console` 会关闭交互式控制台输入。另可为 Owner 单独开启[私聊更新指令](/guide/configuration#owner-私聊更新指令)。

插件可实现 `IPluginActionProvider`，把操作同时提供给控制台与已鉴权的 Dashboard。`plugin actions` 列出插件操作，输入 `plugin action <插件 ID> <操作 ID>` 执行。带 `RequiresConfirmation` 的操作会在控制台提示确认。写法见[插件操作与控制台](/plugin/actions)。

宿主先初始化配置、基础设施并完成 HTTP 监听，再逐个启动适配器，最后加载插件。端口占用等宿主启动错误会在适配器登录前直接退出；单个适配器加载失败不会阻止后续实例加载。

## 实时日志

Dashboard 通过 `GET /api/v1/logs/stream` 接收 SSE（`text/event-stream`），前后端需一起更新；该接口不再使用 WebSocket。接口沿用 API 鉴权，原生 `EventSource` 可通过 `token` 查询参数传入密钥。可选参数 `source` 默认 `all`，`tail` 默认 100、最大 1000。

事件使用 `data: <JSON>` 格式，`type` 为 `connected`、`history` 或 `logs`。`history` 和 `logs` 的 `data` 是日志数组。连接建立或重连时，前端用历史快照替换当前列表，再追加实时日志；重连恢复受 `tail` 上限限制。服务端每 15 秒发送注释心跳，并禁用响应和 Nginx 代理缓冲；其他反向代理也应对该路径关闭缓冲。

日志突发时服务端每批最多推送 100 条已入队日志，前端每约 16 毫秒合并更新，页面保留最近 1000 条。慢客户端的队列同样有界，发送超时或队列满时断开，由浏览器重连。

本地日志默认开启，保留 3 个自然日，可在 Dashboard 日志配置中修改。文件写入使用缓冲，每 250 毫秒刷新；读取历史、切换配置和正常释放日志服务时也会刷新。异常退出时，尚未刷新的日志可能丢失。历史文件扫描在发布锁外进行，不阻塞新日志入队。

API 登录成功、密钥错误和封禁记录单独写入 `logs/api-login-YYYYMMDD.jsonl`，当天达到 8 MiB 后才从 `-000001` 开始分段。其他日志仍写入 `logs/shirobot-YYYYMMDD-000000.jsonl`。两类文件按天保存，沿用同一套本地保存开关和保留天数。关闭本地保存后，登录记录也只保留在内存中。

「运行日志 → API 登录」单独读取最近 1000 条登录记录，包含保留期内旧版混合日志里的登录记录。「全部来源」仍按时间合并展示。升级时不会改写已有日志文件。

## 热加载与热卸载

把插件 DLL 放入插件目录后，可以执行：

```text
plugin load HelloPlugin
```

使用插件 ID 卸载：

```text
plugin unload HelloPlugin
```

宿主会先停止为插件路由新事件，等待正在执行的事件结束，再调用插件清理逻辑并尝试回收程序集加载上下文。

如果日志提示程序集未完全卸载，通常表示插件仍有以下引用：

- 未停止的后台任务或计时器。
- 未释放的配置监听、事件订阅或回调。
- 静态字段持有插件对象或插件类型。
- native 库或第三方框架保存了托管回调。

插件应在 `OnUnloadAsync()` 中释放热卸载或更新时需要立即释放的资源。进程退出不会调用每个插件的
`OnUnloadAsync()`；需要持久化的数据应在运行过程中及时写入，不能依赖退出回调。

Dashboard 的插件 actions 也使用同一套 active-dispatch 计数。执行中的 action 不会与热卸载并发销毁插件对象，插件抛出的异常会被限制在对应 HTTP 请求中。

## 插件市场

`GET /api/v1/plugin-market/plugins` 和 `GET /api/v1/adapter-market/adapters` 分别读取 awesome-shirobot 的 `marketplace.v1.json` 和 `adapters.v1.json`，并为已安装的项目增加 `installed`。普通浏览可复用 24 小时内的内存缓存，插件市场还会写入 `cache/plugin-marketplace.v1.json`。

Dashboard 的「检查更新」会给对应接口加上 `?refresh=1`。与控制台的 `plugin refresh`、`adapter refresh` 一样，宿主会跳过本地缓存，用唯一的请求地址重新拉取市场文件。刷新失败时接口返回 HTTP 503，普通浏览仍可使用上次成功的列表。新版本需要先由 awesome-shirobot 的市场工作流发布到 `automation/refresh-marketplace` 分支，才会出现在市场中。

Dashboard 可按「适用平台」筛选插件。选择具体平台时会包含通用插件，也可以单独查看「通用插件」。插件简介下方会列出适用平台，无法判断时显示「待确认」。市场优先使用条目的 [`models` 声明](/plugin/#上架插件市场)，旧目录根据发布 DLL 的引用推断。详情中的「兼容要求」列出安装所需的实际依赖，通用插件也可能因扩展功能依赖某个平台的程序集。

在「插件 → 发现 → 依赖插件」中可以找到专门为其他插件提供接口的组件，例如 Playground。它们由市场条目中的 `dependencyOnly` 标记单独分组，按需安装和启用，不计入通用插件或各平台的数量。

`POST /api/v1/plugins/install/github` 接受 `repository`，也接受市场提供的 `assetUrl` / `assetName` / `assetSha256`。市场安装会校验 URL 确实属于对应仓库的 GitHub Release、限制下载为 100 MiB、校验 SHA-256，并限制 ZIP 条目数和解压后总大小。两种方式都会先生成 upload preview，再调用原有 confirm 接口安装；`includePrerelease=true` 会从 GitHub releases 列表中包含预发布版本。

通过 Dashboard 上传或市场安装时，插件统一放在 `plugins/<插件 ID>/`，入口 DLL 可与插件 ID 不同名。替换已有插件会保留其 `config.toml`；选择暂不启用时，安装后的入口 DLL 会被禁用，之后可在 Dashboard 中启用。ZIP 包只接受根目录中的入口 DLL，或唯一顶层文件夹中的入口 DLL。手动放入插件目录的规则见[安装插件](/guide/installation#安装插件)。

插件更新包中的 DLL 优先按已安装入口文件名匹配；若文件名不同，ZIP 中只有一个 DLL 时仍可用于更新。ZIP 中有多个 DLL 且找不到原入口文件名时，更新会拒绝选择，以免替换错误的程序集。

## 适配器实例管理

支持一个适配器包创建多个配置实例。在 Dashboard 展开适配器包并点击「添加实例」，填写唯一 ID，配置后启动。各适配器 config.toml 的 instances 包含统一实例清单和各自连接配置，WebUI/CLI 管理都会写回；手动编辑后重启生效。每个实例独立启停、重载和删除；重新上传同一包用于更新 DLL，增加账号请使用「添加实例」。更新会覆盖该包下所有实例使用的版本。

宿主为每个运行实例创建独立的程序集副本，从副本加载适配器，配置仍使用安装目录中的 `config.toml`。替换安装目录里的 DLL 不会改写运行实例的程序集；重载失败时使用运行前的副本恢复，成功卸载后清理副本。

HTTP API 均需要宿主鉴权：

| 接口 | 用途 |
| --- | --- |
| `GET /api/v1/adapter-packages` | 已安装适配器包列表，包含没有实例的包 |
| `DELETE /api/v1/adapter-packages/<包 ID>` | 删除程序集及全部实例 |
| `GET /api/v1/adapters` | 实例列表：id 为实例 ID，package_id 为共享包 ID，config_path 为该包共享配置路径 |
| `POST /api/v1/adapters/<包 ID>/instances` | 创建停用实例，JSON 为 `{"id":"qq-work","name":"工作机器人"}`，name 可省略 |
| `GET/PATCH /api/v1/adapters/<实例 ID>/config` | 读/写实例配置，PATCH 使用 `{"config":{...}}` |
| `POST /api/v1/adapters/<实例 ID>/start` | 启动并保存启用状态 |
| `POST /api/v1/adapters/<实例 ID>/stop` | 停止并保存停用状态 |
| `POST /api/v1/adapters/<实例 ID>/reload` | 重载指定运行实例 |
| `DELETE /api/v1/adapters/<实例 ID>` | 删除实例及连接配置，保留适配器包 |

安装包后需显式创建实例。实例 ID 不能重复或包含路径字符，新增配置不复制凭据。目录、备份和生命周期见[配置与部署](/adapter/deployment#同一个-dll-配置多个实例)，自动回复、后台发送和兼容性见[调用 API](/plugin/apis#适配器实例与后台发送)。

离线管理支持 `adapter create <包 ID> <实例 ID>`、`adapter config <实例 ID>`、`adapter enable|disable <实例 ID>` 和 `adapter remove <实例 ID>`。离线命令在宿主停止时使用，运行中的控制台用 start/stop 即时启停。完整示例见[无 WebUI 管理](/adapter/deployment#没有-webui-时)。

## native 依赖缓存

自动下载的 native 文件位于：

```text
plugins/<插件数据目录>/.shirobot/native/<包名>/<版本>/<RID>/
```

缓存包含 `.complete` 校验标记。删除对应版本目录后，下次加载会重新下载和校验。下载过程中的临时 `.nupkg` 会在成功或失败后删除。

## 内存指标

`plugin list` 命令中的“程序集文件大小”是磁盘 DLL 大小，不是运行时内存。进程工作集包含：

- ShiroBot 宿主与 .NET 运行时。
- 适配器和所有插件。
- GC 堆、JIT 代码和线程栈。
- Avalonia、Skia、HarfBuzz 等 native 内存。

插件的 ALC 独立，但共享进程和 GC 堆，宿主无法通过普通运行时 API 精确拆分各插件的完整工作集。

## 更新前备份

升级宿主、插件或适配器前，建议备份：

```text
config.toml
adapters/**/config.toml
adapters/*.toml
plugins/**/config.toml
plugins/**/其他业务数据
```

`.shirobot/native` 是可重新生成的缓存，通常不需要备份。
