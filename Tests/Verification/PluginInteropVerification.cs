using ShiroBot.Integrations.Avalonia;
using System.Buffers;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.Adapters;
using ShiroBot.Adapters.Compatibility;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Model.Discord;
using ShiroBot.Model.QQ;
using ShiroBot.Model.Telegram;
using ShiroBot.Packages;
using ShiroBot.Plugins;
using ShiroBot.Plugins.Loading;
using ShiroBot.Plugins.Services;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Verification;

/// <summary>
///     插件生命周期作用域、按名称调用的服务和事件总线：
///     用 Templates/Examples/PluginInterop 的两个示例插件在真实的可回收 ALC 里加载、互相调用、单独热替换提供方，
///     最后卸载并确认两个 ALC 都能被回收。
/// </summary>
internal static class PluginInteropVerification
{
    public static async Task RunAsync()
    {
        await VerifyLifetimeScopeAsync();
        await VerifyStoppingScopeCreationAsync();
        await VerifyAdapterLifetimeAsync();
        await VerifyNamedServicesAsync();
        await PluginContractVerification.RunAsync();
        VerifyEnumArrayDefaults();
        await VerifySamplePluginsAsync();
    }

    private static async Task VerifyLifetimeScopeAsync()
    {
        var order = new List<string>();
        var scope = new PluginLifetimeScope();
        var ticks = 0;
        scope.SetInterval(TimeSpan.FromMilliseconds(10), _ =>
        {
            Interlocked.Increment(ref ticks);
            return Task.CompletedTask;
        });
        var timeoutFired = false;
        var cancelledTimeout = scope.SetTimeout(TimeSpan.FromMilliseconds(20), _ =>
        {
            timeoutFired = true;
            return Task.CompletedTask;
        });
        cancelledTimeout.Dispose();
        var loopObservedStop = false;
        _ = scope.Run(async token =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                loopObservedStop = true;
                throw;
            }
        });
        scope.Defer(() =>
        {
            order.Add("first");
            return ValueTask.CompletedTask;
        });
        var removed = scope.Defer(() =>
        {
            order.Add("removed");
            return ValueTask.CompletedTask;
        });
        removed.Dispose();
        var resource = scope.Track(new Probe(order, "resource"));
        var child = scope.CreateScope();
        child.Defer(() =>
        {
            order.Add("child");
            return ValueTask.CompletedTask;
        });
        await Task.Delay(100);

        scope.Cancel();
        await scope.StopTasksAsync().WaitAsync(TimeSpan.FromSeconds(2));
        if (!loopObservedStop || ticks == 0 || timeoutFired || resource.Disposed || order.Count != 0)
            throw new InvalidOperationException(
                "Stopping a plugin lifetime must end tasks and timers before releasing resources.");
        // OnUnload 期间仍可以登记资源。
        scope.Defer(() =>
        {
            order.Add("during-unload");
            return ValueTask.CompletedTask;
        });
        await scope.DisposeResourcesAsync().WaitAsync(TimeSpan.FromSeconds(2));
        if (!order.SequenceEqual(["child", "during-unload", "resource", "first"]))
            throw new InvalidOperationException("Plugin lifetime resources must be released in reverse order: " +
                                                string.Join(",", order));
        try
        {
            _ = scope.Run(_ => Task.CompletedTask);
            throw new InvalidOperationException("A stopped lifetime accepted a task.");
        }
        catch (ObjectDisposedException)
        {
        }

        // 子作用域可以单独释放，不影响所在作用域。
        var parent = new PluginLifetimeScope();
        var feature = parent.CreateScope();
        var featureStopped = false;
        _ = feature.Run(async token =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                featureStopped = true;
            }
        });
        await feature.DisposeAsync();
        if (!featureStopped || parent.Stopping.IsCancellationRequested)
            throw new InvalidOperationException("Disposing a child scope must stop only its own work.");
        await parent.DisposeResourcesAsync();
        Console.WriteLine("Plugin lifetime scope task, timer and reverse-order release verification passed.");
    }

    private static async Task VerifyStoppingScopeCreationAsync()
    {
        var parent = new PluginLifetimeScope();
        var child = parent.CreateScope();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = child.Run(async _ =>
        {
            started.SetResult();
            await release.Task;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var cancellationRejected = false;
        await using var callback = parent.Stopping.Register(() =>
        {
            try
            {
                parent.CreateScope();
            }
            catch (ObjectDisposedException)
            {
                cancellationRejected = true;
            }
        });
        var stopping = parent.StopTasksAsync();
        try
        {
            if (!cancellationRejected || stopping.IsCompleted)
                throw new InvalidOperationException(
                    "Stopping must reject scopes even in cancellation callbacks and wait for existing child tasks.");
            foreach (var scope in new IPluginLifetime[] { parent, child })
                try
                {
                    scope.CreateScope();
                    throw new InvalidOperationException("Stopping accepted a new child scope.");
                }
                catch (ObjectDisposedException)
                {
                }
        }
        finally
        {
            release.TrySetResult();
            await work.WaitAsync(TimeSpan.FromSeconds(2));
            await stopping.WaitAsync(TimeSpan.FromSeconds(2));
            await parent.DisposeAsync();
        }

        Console.WriteLine("Stopping scope creation and child task drain verification passed.");
    }

    /// <summary>适配器每次启动拿到新的作用域；停止时先取消、再 StopAsync、再等任务、最后释放资源。</summary>
    private static async Task VerifyAdapterLifetimeAsync()
    {
        var adapter = new LifetimeAdapter();
        await AdapterManager.StartAdapterAsync(adapter);
        var first = adapter.Lifetime;
        var firstLoop = adapter.Loop!;
        var firstResource = adapter.Resource!;
        await AdapterManager.StopAdapterAsync(adapter);
        if (!adapter.StoppingCancelledBeforeStop || !firstLoop.IsCompleted || !firstResource.Disposed ||
            firstResource.DisposedBeforeStop)
            throw new InvalidOperationException(
                "Adapter lifetimes must cancel, call StopAsync, stop tasks and then release resources.");

        await AdapterManager.StartAdapterAsync(adapter);
        if (ReferenceEquals(adapter.Lifetime, first) || adapter.Lifetime.Stopping.IsCancellationRequested)
            throw new InvalidOperationException("Every adapter start must get a fresh lifetime.");
        await AdapterManager.StopAdapterAsync(adapter);

        // 未实现 ILifetimeAwareAdapter 的旧适配器照常启动和停止。
        var legacy = new VerificationAdapter("legacy");
        await AdapterManager.StartAdapterAsync(legacy);
        await AdapterManager.StopAdapterAsync(legacy);
        Console.WriteLine("Adapter lifetime per start and stop order verification passed.");
    }

    /// <summary>枚举数组默认值按名称或数值逐个转换，不经过 JsonSerializer（组件的枚举类型会被它缓存而拉住程序集）。</summary>
    private static void VerifyEnumArrayDefaults()
    {
        var create = typeof(ConfigManager).GetMethod("CreateConfigDefaults",
            BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(typeof(EnumArrayConfig));
        var config = (EnumArrayConfig)create.Invoke(null, null)!;
        if (!config.Modes.SequenceEqual([DayOfWeek.Tuesday, DayOfWeek.Sunday]) || !config.Numbers.SequenceEqual([1, 2]))
            throw new InvalidOperationException("Array config defaults must accept enum names and numbers.");
        Console.WriteLine("Config array default conversion verification passed.");
    }

    private static async Task VerifyNamedServicesAsync()
    {
        var registry = new PluginServiceRegistry();
        var providerLifetime = new PluginLifetimeScope();
        using var provider = new PluginServiceScope(registry, "provider", lifetime: providerLifetime);
        using var consumer = new PluginServiceScope(registry, "consumer");
        JsonObject? received = null;
        provider.Provide("math.add", (arguments, _) =>
        {
            received = (JsonObject)arguments!;
            return Task.FromResult<JsonNode?>(new JsonObject
                { ["sum"] = (int)arguments!["a"]! + (int)arguments["b"]! });
        });
        provider.Provide("math.fail", (_, _) => throw new FormatException("bad input"));

        var input = new JsonObject { ["a"] = 2, ["b"] = 3 };
        var result = await consumer.CallAsync("math.add", input);
        if ((int?)result?["sum"] != 5 || ReferenceEquals(received, input))
            throw new InvalidOperationException(
                "Named services must return results and copy arguments between plugins.");
        try
        {
            await consumer.CallAsync("math.fail");
            throw new InvalidOperationException("A failing service did not throw.");
        }
        catch (PluginServiceException ex) when (ex.RemoteType == typeof(FormatException).FullName &&
                                                ex.InnerException is null)
        {
        }

        try
        {
            provider.Provide("math.add", (_, _) => Task.FromResult<JsonNode?>(null));
            throw new InvalidOperationException("A duplicate name was accepted.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("already provided"))
        {
        }

        // 按前缀发现服务：带描述副本、按名称排序。
        var metadata = new JsonObject { ["description"] = "Add numbers" };
        provider.Provide("math.tool.mul", (_, _) => Task.FromResult<JsonNode?>(null), metadata);
        provider.Provide("math.tool.div", (_, _) => Task.FromResult<JsonNode?>(null));
        metadata["description"] = "changed";
        var found = consumer.Find("math.tool.");
        if (found is not
                [{ Name: "math.tool.div", ProviderId: "provider", Metadata: null }, { Name: "math.tool.mul" } mul] ||
            (string?)mul.Metadata?["description"] != "Add numbers")
            throw new InvalidOperationException("Find must list prefixed services with copied metadata.");
        mul.Metadata!["description"] = "mutated";
        if ((string?)consumer.Find("math.tool.mul")[0].Metadata?["description"] != "Add numbers")
            throw new InvalidOperationException("Find must return copies of the metadata.");

        // 提供方开始卸载：立即停止接收调用。
        providerLifetime.Cancel();
        if (consumer.IsAvailable("math.add"))
            throw new InvalidOperationException("A stopping provider must not be reported as available.");
        registry.DetachInterop(provider.Owner);
        if (consumer.IsAvailable("math.add") || consumer.Find("math.").Count != 0)
            throw new InvalidOperationException("A detached provider must stop serving and stop being listed.");
        try
        {
            await consumer.CallAsync("math.add", input);
            throw new InvalidOperationException("A detached service was called.");
        }
        catch (PluginServiceUnavailableException)
        {
        }

        // 事件总线：每个订阅者拿到独立副本，处理失败不影响发布者和其他订阅者。
        var bus = new PluginEventBusScope(registry, "listener", async work =>
        {
            await work();
            return true;
        }, new PluginLifetimeScope());
        var failing = new PluginEventBusScope(registry, "failing", async work =>
        {
            await work();
            return true;
        }, new PluginLifetimeScope());
        JsonNode? first = null;
        bus.On("demo.topic", (payload, _) =>
        {
            first = payload;
            return Task.CompletedTask;
        });
        failing.On("demo.topic", (_, _) => throw new InvalidOperationException("listener failed"));
        var payload = new JsonObject { ["value"] = 1 };
        var delivered = await bus.EmitAsync("demo.topic", payload);
        if (delivered != 2 || (int?)first?["value"] != 1 || ReferenceEquals(first, payload))
            throw new InvalidOperationException("The plugin event bus must deliver copies to every subscriber.");
        registry.DetachInterop(bus.Owner);
        registry.DetachInterop(failing.Owner);
        if (await bus.EmitAsync("demo.topic", payload) != 0)
            throw new InvalidOperationException("Detached subscribers must not receive events.");
        await VerifyReloadedOwnerIsolationAsync();
        await VerifyInvalidJsonBytesAsync();
        VerifyEnumUnderscoreRoundTrip();
        Console.WriteLine("Named plugin services and event bus verification passed.");
    }

    /// <summary>旧实例在新实例加载后才收尾（卸载超时）时，只能注销自己的服务和订阅。</summary>
    private static async Task VerifyReloadedOwnerIsolationAsync()
    {
        var registry = new PluginServiceRegistry();
        PluginInvoker direct = async work =>
        {
            await work();
            return true;
        };
        var oldServices = new PluginServiceScope(registry, "reloaded", lifetime: new PluginLifetimeScope());
        var oldBus = new PluginEventBusScope(registry, oldServices.Owner, direct, new PluginLifetimeScope());
        oldServices.Provide("reload.old", (_, _) => Task.FromResult<JsonNode?>(null));
        oldBus.On("reload.topic", (_, _) => Task.CompletedTask);
        registry.DetachInterop(oldServices.Owner);

        using var newServices = new PluginServiceScope(registry, "reloaded", lifetime: new PluginLifetimeScope());
        var newBus = new PluginEventBusScope(registry, newServices.Owner, direct, new PluginLifetimeScope());
        newServices.Provide("reload.ping", (_, _) => Task.FromResult<JsonNode?>(JsonValue.Create("pong")));
        newBus.On("reload.topic", (_, _) => Task.CompletedTask);

        // 旧实例晚到的收尾。
        oldServices.Dispose();
        registry.DetachInterop(oldServices.Owner);
        if (!newServices.IsAvailable("reload.ping") || (string?)await newServices.CallAsync("reload.ping") != "pong" ||
            await newBus.EmitAsync("reload.topic") != 1)
            throw new InvalidOperationException(
                "Late cleanup of an old plugin instance removed the reloaded instance's services.");
    }

    private static async Task VerifyInvalidJsonBytesAsync()
    {
        var registry = new PluginServiceRegistry();
        using var provider = new PluginServiceScope(registry, "bytes");
        using var consumer = new PluginServiceScope(registry, "caller");
        try
        {
            provider.ProvideUtf8("bytes.bad-metadata", (_, _) => Task.FromResult(ReadOnlyMemory<byte>.Empty),
                "{"u8.ToArray());
            throw new InvalidOperationException("Invalid service metadata was accepted.");
        }
        catch (ArgumentException)
        {
        }

        if (consumer.Find("bytes.").Count != 0)
            throw new InvalidOperationException("A rejected service must not be listed.");

        provider.ProvideUtf8("bytes.bad-result",
            (_, _) => Task.FromResult<ReadOnlyMemory<byte>>("not json"u8.ToArray()));
        try
        {
            await consumer.CallAsync("bytes.bad-result");
            throw new InvalidOperationException("An invalid result was returned.");
        }
        catch (PluginServiceException ex) when (ex.RemoteType == typeof(JsonException).FullName)
        {
        }

        try
        {
            await consumer.CallUtf8Async("bytes.bad-result", "[1,"u8.ToArray());
            throw new InvalidOperationException("Invalid arguments were sent.");
        }
        catch (ArgumentException)
        {
        }
    }

    private static void VerifyEnumUnderscoreRoundTrip()
    {
        foreach (var mode in new[] { UnderscoreMode.Plain, UnderscoreMode.Foo_Bar, UnderscoreMode.HTTPServer })
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                PluginJsonIO.WriteEnum(writer, mode);
            }

            var reader = new Utf8JsonReader(buffer.WrittenSpan);
            reader.Read();
            if (PluginJsonIO.ReadEnum<UnderscoreMode>(ref reader, "mode") != mode)
                throw new InvalidOperationException($"Enum member {mode} did not survive a JSON round trip.");
        }
    }

    /// <summary>
    ///     开发者自检：把任意插件 DLL（连同所在目录的依赖）加载进隔离的插件目录，运行一段时间后卸载，
    ///     报告程序集能否被回收。用法：<c>dotnet run --project Tests/Verification -- --plugin-unload-check 插件.dll [秒数] [--message 文本] [--hold]</c>；
    ///     <c>--message</c> 在加载后向插件投递一条群消息，检查处理消息（解析、渲染）之后能否回收；
    ///     <c>--hold</c> 在未能回收时保持进程，便于用 dotnet-dump 查找残留引用。
    /// </summary>
    public static async Task CheckPluginUnloadAsync(string dllPath, int runSeconds, bool holdOnFailure = false,
        string? message = null)
    {
        dllPath = Path.GetFullPath(dllPath);
        var root = Path.Combine(Path.GetTempPath(), "ShiroBot.UnloadCheck", Guid.NewGuid().ToString("N"));
        var pluginRoot = Path.Combine(root, "plugins");
        var target = Path.Combine(pluginRoot, Path.GetFileNameWithoutExtension(dllPath));
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(dllPath)!))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));

        var logs = new HostLogHub();
        var botContext = new BotContext(null, [], [], new WebHostContext("http://127.0.0.1", false), logs);
        var adapter = new VerificationAdapter("qq");
        botContext.RegisterAdapter(adapter);
        var runtime = new HostRuntimeState(DateTimeOffset.UtcNow);
        var resolver = new SharedAssemblyResolver();
        // 与宿主启动时一样提供 SDK、内置 Model 包和 Avalonia 渲染，按真实环境加载第三方插件。
        resolver.Register(["ShiroBot.SDK"], AssemblyLoadContext.Default);
        botContext.AttachRenderer(AvaloniaIntegration.PrepareRenderer("Light"));
        resolver.Register(["Avalonia", "SkiaSharp", "HarfBuzzSharp", "MicroCom"], AssemblyLoadContext.Default);
        var models = new ModelPackageRegistry(resolver);
        models.RegisterBuiltIn(typeof(QGroup).Assembly);
        models.RegisterBuiltIn(typeof(DiscordUser).Assembly);
        models.RegisterBuiltIn(typeof(TelegramUser).Assembly);
        var manager = new PluginManager(botContext, resolver, models, runtime, logs) { PluginRootPath = pluginRoot };
        var dispatcher = new HostEventDispatcher(new Lock(), botContext.ReplySubscriptions, runtime, logs);
        try
        {
            await manager.ScheduleLoadPluginByName(dispatcher, new PluginRouteConfig(),
                Path.Combine(target, Path.GetFileName(dllPath)));
            var id = manager.GetLoadedPluginNames().SingleOrDefault()
                     ?? throw new InvalidOperationException("The plugin did not load: " + string.Join(" | ",
                         logs.GetHistory("system", 20).Select(log => log.Message)));
            Console.WriteLine($"Loaded {id}; running {runSeconds}s before unloading.");
            if (message is not null)
            {
                // Exercise what the plugin does on a real message (parsing, rendering), not only its idle state.
                var loaded = manager.GetLoadedPluginSnapshot().Single();
                var group = new MessageEvent
                {
                    Platform = "qq", MessageId = "unload-check", Channel = Channel.Group("group"),
                    Sender = new User("user"), Segments = [new TextSegment(message)]
                };
                using (AdapterExecutionContext.Enter("qq"))
                {
                    await loaded.DispatchAsync<IBotEventSubscriber>(subscriber => subscriber.OnEventAsync(group));
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(runSeconds));
            if (message is not null)
                Console.WriteLine($"{id} sent {adapter.MessageService.Sent.Count} message(s) for the test message: " +
                                  string.Join(" | ", adapter.MessageService.Sent.Select(sent =>
                                      string.Join(" + ", sent.Segments.Select(segment => segment.GetType().Name)))));
            if (!await manager.ScheduleUnloadPluginByName(dispatcher, id))
                throw new InvalidOperationException($"{id} refused to unload.");
            var notice = JsonSerializer.Serialize(runtime.CreateRestartNotice("plugin"));
            if (!notice.Contains("\"recommended\":false") && holdOnFailure)
            {
                // Keep the leaked assembly in memory so a debugger or dotnet-dump can find what still references it.
                Console.WriteLine($"{id} is still referenced. Process {Environment.ProcessId} is held; " +
                                  $"run `dotnet-dump collect -p {Environment.ProcessId}`, then press Enter.");
                await Console.In.ReadLineAsync();
            }

            if (!notice.Contains("\"recommended\":false"))
                throw new InvalidOperationException($"{id} unloaded its logic but its assembly is still referenced: " +
                                                    string.Join(" | ",
                                                        logs.GetHistory("system", 20).Select(log => log.Message)
                                                            .Where(message =>
                                                                message.Contains("存活") || message.Contains("残留"))));
            Console.WriteLine($"Plugin unload check passed: {id} loaded, ran and released its assembly.");
        }
        finally
        {
            await manager.UnloadAllAsync(dispatcher);
            try
            {
                Directory.Delete(root, true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>
    ///     A plugin that renders a control with its own Avalonia property must still release its assembly: the host
    ///     removes the plugin's types from Avalonia's process-wide property caches when it unloads.
    /// </summary>
    public static async Task VerifyAvaloniaUnloadAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ShiroBot.AvaloniaUnload", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "ShiroBot.AvaloniaUnloadProbe.dll");
        // 只复制文件，不在测试进程里引用探针的类型，避免它进入默认 ALC。
        File.Copy(Path.Combine(AppContext.BaseDirectory, "ShiroBot.AvaloniaUnloadProbe.dll"), path);
        try
        {
            await CheckPluginUnloadAsync(path, 0);
            Console.WriteLine("Avalonia plugin control render and unload verification passed.");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    ///     开发者自检：只复制适配器 DLL（不带配置，以默认配置启动），加载、运行一段时间后停止并卸载，报告程序集能否被回收。
    ///     用法：<c>dotnet run --project Tests/Verification -- --adapter-unload-check 适配器.dll [秒数]</c>。
    /// </summary>
    public static async Task CheckAdapterUnloadAsync(string dllPath, int runSeconds)
    {
        dllPath = Path.GetFullPath(dllPath);
        var root = Path.Combine(Path.GetTempPath(), "ShiroBot.UnloadCheck", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, Path.GetFileName(dllPath));
        File.Copy(dllPath, path);
        var id = AdapterContractProbe.ReadMetadata(path)?.Id
                 ?? throw new InvalidOperationException("The DLL does not declare an adapter.");

        var logs = new HostLogHub();
        var resolver = new SharedAssemblyResolver();
        resolver.Register(["ShiroBot.SDK"], AssemblyLoadContext.Default);
        var models = new ModelPackageRegistry(resolver);
        models.RegisterBuiltIn(typeof(QGroup).Assembly);
        models.RegisterBuiltIn(typeof(DiscordUser).Assembly);
        models.RegisterBuiltIn(typeof(TelegramUser).Assembly);
        var runtime = new HostRuntimeState(DateTimeOffset.UtcNow);
        var context = new BotContext(null, [], [], new WebHostContext("http://127.0.0.1", false), logs);
        var dispatcher = new HostEventDispatcher(new Lock(), context.ReplySubscriptions, runtime, logs);
        var manager = new AdapterManager(root, resolver, models, context, new AdapterEventBridge(dispatcher), runtime,
            logs);
        try
        {
            await manager.LoadByIdAsync(id, path).WaitAsync(TimeSpan.FromSeconds(60));
            Console.WriteLine($"Loaded adapter {id}; running {runSeconds}s before stopping.");
            await Task.Delay(TimeSpan.FromSeconds(runSeconds));
            // 走一遍配置热重载：比较配置指纹不能拉住适配器的程序集。
            await manager.ApplyConfigByIdAsync(id).WaitAsync(TimeSpan.FromSeconds(60));
            await manager.StopByIdAsync(id).WaitAsync(TimeSpan.FromSeconds(60));
            Console.WriteLine($"Adapter unload check passed: {id} started, stopped and released its assembly.");
        }
        catch
        {
            foreach (var log in logs.GetHistory("system", 30)) Console.WriteLine(log.Message);
            throw;
        }
        finally
        {
            await manager.StopForShutdownAsync();
            try
            {
                Directory.Delete(root, true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static async Task VerifySamplePluginsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "ShiroBot.Verification", Guid.NewGuid().ToString("N"));
        var pluginRoot = Path.Combine(root, "plugins");
        Directory.CreateDirectory(pluginRoot);
        // 只复制文件，不在测试进程里引用示例插件的类型，避免它们进入默认 ALC。
        foreach (var file in new[] { "ShiroBot.Samples.Greeter.dll", "ShiroBot.Samples.GreeterClient.dll" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(pluginRoot, file));

        var adapter = new VerificationAdapter("qq");
        var logs = new HostLogHub();
        var botContext = new BotContext(null, [], [], new WebHostContext("http://127.0.0.1", false), logs);
        botContext.RegisterAdapter(adapter);
        var runtime = new HostRuntimeState(DateTimeOffset.UtcNow);
        var resolver = new SharedAssemblyResolver();
        var manager = new PluginManager(botContext, resolver, new ModelPackageRegistry(resolver), runtime, logs)
            { PluginRootPath = pluginRoot };
        var dispatcher = new HostEventDispatcher(new Lock(), botContext.ReplySubscriptions, runtime, logs);
        var routes = new PluginRouteConfig();
        var messageId = 0;


        try
        {
            await manager.ScheduleLoadPluginByName(dispatcher, routes, "sample-greeter");
            await manager.ScheduleLoadPluginByName(dispatcher, routes, "sample-greeter-client");
            if (!manager.GetLoadedPluginNames().Order().SequenceEqual(["sample-greeter", "sample-greeter-client"]))
                throw new InvalidOperationException("The sample plugins did not load.");

            if (await GreetAsync("小白") != "你好，小白！")
                throw new InvalidOperationException("The sample client could not call the greeter service.");

            // 只卸载提供方：调用方不受影响，调用时得到“服务不可用”。
            if (!await manager.ScheduleUnloadPluginByName(dispatcher, "sample-greeter"))
                throw new InvalidOperationException(
                    "A named-service provider must unload while its caller stays loaded.");
            if (await GreetAsync("小白") != "问候服务没有加载。")
                throw new InvalidOperationException(
                    "Calling an unloaded provider must report the service as unavailable.");

            // 重新加载提供方：调用方不重新加载就能继续使用。
            await manager.ScheduleLoadPluginByName(dispatcher, routes, "sample-greeter");
            if (await GreetAsync("小红") != "你好，小红！")
                throw new InvalidOperationException("The reloaded provider did not serve the existing caller.");

            if (!await manager.ScheduleUnloadPluginByName(dispatcher, "sample-greeter-client") ||
                !await manager.ScheduleUnloadPluginByName(dispatcher, "sample-greeter"))
                throw new InvalidOperationException("The sample plugins did not unload.");
            var notice = JsonSerializer.Serialize(runtime.CreateRestartNotice("plugin"));
            if (!notice.Contains("\"recommended\":false"))
            {
                foreach (var log in logs.GetHistory("system", 50)) Console.WriteLine(log.Message);
                throw new InvalidOperationException("The sample plugins' assemblies were not released: " + notice);
            }

            Console.WriteLine("Sample plugin interop, provider hot swap and clean unload verification passed.");
        }
        finally
        {
            await manager.UnloadAllAsync(dispatcher);
            Directory.Delete(root, true);
        }

        return;

        async Task<string> GreetAsync(string name)
        {
            var client = manager.GetLoadedPluginSnapshot().Single(plugin => plugin.Name == "sample-greeter-client");
            var message = new MessageEvent
            {
                Platform = "qq", MessageId = "greet-" + Interlocked.Increment(ref messageId),
                Channel = Channel.Group("group"), Sender = new User("user"),
                Segments = [new TextSegment("#greet " + name)]
            };
            var before = adapter.MessageService.Messages.Count;
            using (AdapterExecutionContext.Enter("qq"))
            {
                await client.DispatchAsync<IBotEventSubscriber>(subscriber => subscriber.OnEventAsync(message));
            }

            return adapter.MessageService.Messages.Count == before + 1
                ? adapter.MessageService.Messages[^1]
                : throw new InvalidOperationException("The sample client did not reply exactly once.");
        }
    }

    private sealed class EnumArrayConfig
    {
        // Written by configuration serializers or reflection-based probes.
        // ReSharper disable once AutoPropertyCanBeMadeGetOnly.Local
        [ConfigField("Modes.", Default = "[\"tuesday\", 0]")]
        public DayOfWeek[] Modes { get; set; } = [];

        // Written by configuration serializers or reflection-based probes.
        // ReSharper disable once AutoPropertyCanBeMadeGetOnly.Local
        [ConfigField("Numbers.", Default = "[1, 2]")]
        public int[] Numbers { get; set; } = [];
    }

    // Exercise the enum codec with deliberately unusual names, including every value.
    // ReSharper disable InconsistentNaming, UnusedMember.Local
    private enum UnderscoreMode
    {
        Plain,
        Foo_Bar,
        HTTPServer
    }

    private sealed class LifetimeAdapter : IBotAdapter, ILifetimeAwareAdapter
    {
        public Task? Loop { get; private set; }
        public StopProbe? Resource { get; private set; }
        public bool StoppingCancelledBeforeStop { get; private set; }
        public IConfigContext Config { get; set; } = null!;
        public IConsoleLogger Logger { get; set; } = null!;
        public string Platform => "lifetime-adapter";
        public IMessageService Message => throw new NotSupportedException();
        public IChannelService Channel => throw new NotSupportedException();
        public IUserService User => throw new NotSupportedException();
        public IEventService Event => throw new NotSupportedException();

        public Task StartAsync()
        {
            Resource = Lifetime.Track(new StopProbe());
            Loop = Lifetime.Run(token => Task.Delay(Timeout.Infinite, token));
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            StoppingCancelledBeforeStop = Lifetime.Stopping.IsCancellationRequested;
            Resource!.DisposedBeforeStop = Resource.Disposed;
            return Task.CompletedTask;
        }

        public IPluginLifetime Lifetime { get; set; } = null!;
    }

    private sealed class StopProbe : IDisposable
    {
        public bool Disposed { get; private set; }
        public bool DisposedBeforeStop { get; set; }

        public void Dispose()
        {
            Disposed = true;
        }
    }

    private sealed class Probe(List<string> order, string name) : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
            order.Add(name);
        }
    }
}