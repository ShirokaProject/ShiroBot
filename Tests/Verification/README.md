# Verification

Run the standard checks with `dotnet run --project Tests/Verification`.

To check that a plugin or adapter DLL releases its collectible assembly after unloading, load it
into an isolated temporary host directory, let it run for a few seconds and unload it:

```sh
dotnet run --project Tests/Verification -- --plugin-unload-check path/to/Plugin.dll [seconds] [--message text] [--hold]
dotnet run --project Tests/Verification -- --adapter-unload-check path/to/Adapter.dll [seconds]
```

The plugin check copies the DLL's whole directory and provides the host's Avalonia renderer.
`--message` delivers one group message to the plugin after it loads, so parsing, network access and
rendering are exercised before the unload. `--hold` keeps the process alive when the assembly is still
referenced, so `dotnet-dump` or a debugger can find what holds it. The adapter check copies only the DLL, starts it
with a default config (never your real credentials), applies one config reload and stops it.
`--plugin-interop` runs the lifetime, named service and event bus checks with `Templates/Examples/PluginInterop`.

For system-font selection and actual Avalonia headless rendering checks:

```sh
dotnet run --project Tests/Verification -- --avalonia-fonts
```

This checks the Windows, macOS and Linux font preferences, missing-font fallback,
theme resources, and the baselines of mixed Chinese/numeric and numeric-only
metrics. Run it again with `SHIROBOT_DEFAULT_FONT_FAMILY` set to an installed font
to verify the explicit override. Without an installed supported CJK font, the
alignment check is skipped and the platform default is preserved.

For the installed old-version → requested new-version integration checks:

```sh
python3 Tests/Verification/run_update_integration.py --dashboard-dist ../Shirobot.Dashboard/dist
```

The Dashboard path is optional. Two actual loadable component builds (`1.0.0` and `2.0.0`) are created in a temporary directory. An isolated host with API authentication enabled installs the old ZIP via HTTP upload. A loopback Release server supplies the new release metadata and ZIP downloads, so the suite needs no GitHub repository or platform credentials.

The checks also cover deferred plugin deletion, cancellation of staged/console updates on deletion, blocking reinstalls while deletion is pending, and avoiding resurrection at startup. The checks cover plugin HTTP updates, console `update check plugins` / `update confirm`, plugin unload failure and staged application, adapter HTTP updates, pinned adapter assemblies and staged application, adapter startup failure with rollback, and process shutdown without waiting for a pinned assembly. Assertions inspect the running component version, installed files, obsolete file removal, and preservation of user configuration and data. Staged application uses the same startup applier after stopping the component; it does not reboot the machine or restart the host process.

The runner prints an artifact directory containing the old/new packages, each isolated installation, and `report.json`. Keep that directory to inspect a failure. For Windows verification, run the same Python script with .NET 11 installed (`python` may be the appropriate command there).

For actual macOS arm64 host self-update and terminal restart checks, publish two
single-file, framework-dependent hosts from the current source into separate
directories, with host versions `0.9.4` and `0.9.5`, and run:

```sh
python3 Tests/Verification/run_host_restart_integration.py \
  --old-publish /tmp/shiro-host-old --new-publish /tmp/shiro-host-new \
  --install-dir ../demo
```

The runner uses a controlling PTY, verifies two console restarts and an HTTP
restart preserve the foreground process and keyboard input, and tests startup
failure on an occupied API port. It then calls the About page's check/apply
endpoints and verifies a real ZIP download, executable replacement, process
restart, version change, backup cleanup and embedded Dashboard. Release metadata
comes from the live GitHub repository; a loopback download proxy serves the
rebuilt new package. The expected latest release must match `--new-version`.
The install directory must be stopped first. Existing configuration, plugins and
adapters are preserved, a temporary test config disables adapter loading, and
the newest executable is left installed with the test process stopped.

首次渲染延迟初始化（独立进程运行）：

```sh
dotnet run --project Tests/Verification/ShiroBot.Verification.csproj -c Release -- --avalonia-lazy
```

覆盖首次渲染前 Bitmap 解码、取消请求不启动 Application、并发首次渲染与 PNG 一致性。

回复订阅和日志慢客户端的内存保留回归：

```sh
dotnet run --project Tests/Verification/ShiroBot.Verification.csproj -c Release -- --memory-retention
```

覆盖无消息时到期清理、保留订阅句柄不再保留回调、卸载所属插件释放回调、定时器不保留临时上下文，以及慢日志订阅者的有界缓存。此验证中的强制 GC 仅用于检查对象可回收性。

日志持久化与 SSE 集成回归：

```bash
dotnet run --project Tests/Verification/ShiroBot.Verification.csproj -- --local-logs
```

覆盖本地文件、保留清理、配置热更新、历史快照与实时边界、突发批量发送、慢客户端，以及真实 HTTP 下的鉴权、SSE 帧、多行与中文、心跳、断开释放和重连历史。

启动顺序回归：`dotnet run --project Tests/Verification/ShiroBot.Verification.csproj -- --startup-order`。以独立宿主进程验证端口占用时不启动组件，以及 HTTP 就绪、适配器逐个启动、插件加载和正常退出的顺序。
