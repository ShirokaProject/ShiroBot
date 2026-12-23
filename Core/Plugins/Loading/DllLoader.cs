using System.Reflection;
using System.Runtime.Loader;
using ShiroBot.Components.Updates;
using ShiroBot.SDK.Abstractions;
using ShiroBot.Integrations.Avalonia;

namespace ShiroBot.Plugins.Loading;

/// <summary>
///     通用 DLL 加载器。原来只支持可回收 ALC 加载首个 T 实例；现在扩展为：
///     1. 可选 collectible / non-collectible；
///     2. 可注入 <see cref="SharedAssemblyResolver" />，让插件复用宿主和 Default ALC 中的共享契约；
///     3. 暴露 <see cref="Alc" /> 供宿主管理插件生命周期。
/// </summary>
public class DllLoader<T>
    where T : class
{
    private readonly bool _collectible;
    private readonly PluginDependencyLayout _dependencyLayout;
    private readonly Action? _onShadowCleanupPending;
    private readonly string? _shadowCleanupRoot;
    private readonly bool _shadowCopy;
    private readonly SharedAssemblyResolver? _shared;
    private PluginAssemblyLoadContext? _alc;
    private WeakReference? _alcWeakReference;
    private string? _shadowRoot;

    public DllLoader()
        : this(true, null, null)
    {
    }

    public DllLoader(bool collectible, SharedAssemblyResolver? shared)
        : this(collectible, shared, null)
    {
    }

    internal DllLoader(
        bool collectible,
        SharedAssemblyResolver? shared,
        PluginDependencyLayout? dependencies,
        bool shadowCopy = false,
        string? shadowCleanupRoot = null,
        Action? onShadowCleanupPending = null)
    {
        _collectible = collectible;
        _shared = shared;
        _dependencyLayout = dependencies ?? PluginDependencyLayout.Empty;
        _shadowCopy = shadowCopy;
        _shadowCleanupRoot = shadowCleanupRoot;
        _onShadowCleanupPending = onShadowCleanupPending;
    }

    /// <summary>
    ///     当前 ALC 实例。<see cref="Load" /> 之前为 null。
    /// </summary>
    public AssemblyLoadContext? Alc => _alc;

    internal string? LoadedAssemblyPath { get; private set; }

    public T Load(string dllPath, string? typeFullName = null)
    {
        if (_shared is not null) ContractReferencePreflight.Validate(dllPath, _shared);
        // The runtime can reuse a mapped image at the same path while an older ALC is alive.
        // Each plugin load needs a distinct binary path, including its private dependencies.
        var layout = _dependencyLayout;
        if (_shadowCopy) dllPath = CreateReloadShadow(Path.GetFullPath(dllPath), out layout);
        LoadedAssemblyPath = Path.GetFullPath(dllPath);
        _alc = new PluginAssemblyLoadContext(dllPath, _collectible, _shared, layout);
        _alcWeakReference = new WeakReference(_alc);

        var assembly = _alc.LoadFromAssemblyPath(dllPath);

        // The metadata probe already identified the entry point. GetTypes would also
        // materialize every type in the component's bundled dependencies for this ALC.
        static bool IsEntry(Type t) => !t.IsAbstract && !t.IsInterface && typeof(T).IsAssignableFrom(t);
        var primaryType = string.IsNullOrWhiteSpace(typeFullName)
            ? GetLoadableTypes(assembly).FirstOrDefault(IsEntry)
            : assembly.GetType(typeFullName, throwOnError: false, ignoreCase: false);
        if (primaryType is null || primaryType.Assembly != assembly || !IsEntry(primaryType))
            throw new InvalidOperationException($"Type {typeFullName ?? typeof(T).Name} not found in DLL");

        return Activator.CreateInstance(primaryType) as T
               ?? throw new InvalidOperationException("Failed to create dllInstance");
    }

    /// <summary>
    ///     Starts unloading the collectible context. Callers invoke it once the component's code has stopped, which
    ///     is also when the shared Avalonia caches can drop its types without a render refilling them.
    /// </summary>
    public WeakReference? BeginUnload()
    {
        if (_alc is { IsCollectible: true })
        {
            foreach (var assembly in _alc.Assemblies) AvaloniaIntegration.ReleasePluginAssembly(assembly);
            _alc.Unload();
        }

        _alc = null;
        DeleteReloadShadow();

        return _alcWeakReference;
    }

    public static bool WaitForUnload(WeakReference? alcWeakReference, int maxAttempts = 50, int delayMs = 100)
    {
        if (alcWeakReference is null) return true;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            if (!alcWeakReference.IsAlive) return true;

            // Only pay for the cache reset when the context survived a full collection.
            if (attempt == 1) SerializerCacheReset.Clear();

            Thread.Sleep(delayMs);
        }

        return !alcWeakReference.IsAlive;
    }

    private static Type[] GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            var details = string.Join(
                Environment.NewLine,
                ex.LoaderExceptions
                    .Where(loaderException => loaderException is not null)
                    .Select(loaderException => loaderException!.Message));

            throw new InvalidOperationException(
                $"加载程序集类型失败: {assembly.FullName}{Environment.NewLine}{details}", ex);
        }
    }


    //Dispose
    public void Unload()
    {
        BeginUnload();
    }

    private string CreateReloadShadow(string assemblyPath, out PluginDependencyLayout layout)
    {
        var sourceRoot = Path.GetDirectoryName(assemblyPath)!;
        _shadowRoot = Path.Combine(Path.GetTempPath(), "ShiroBot", "plugin-reload", Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var source in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
            {
                if (!ReloadShadow.IsLoadFile(source)) continue;
                var target = Path.Combine(_shadowRoot, Path.GetRelativePath(sourceRoot, source));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target);
            }

            // Loose DLLs in the shared plugins root must not pick up another plugin's native files.
            layout = _dependencyLayout;
            if (_shadowCleanupRoot is null || !sourceRoot.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_shadowCleanupRoot)), StringComparison.OrdinalIgnoreCase))
                layout = layout.WithBundledAssets(PluginNativeBundle.Read(sourceRoot, _shadowRoot));
            return Path.Combine(_shadowRoot, Path.GetFileName(assemblyPath));
        }
        catch
        {
            DeleteReloadShadow();
            throw;
        }
    }

    internal string? DetachShadowDirectory()
    {
        var path = _shadowRoot;
        _shadowRoot = null;
        return path;
    }

    private void DeleteReloadShadow()
    {
        CleanupDetachedShadow(DetachShadowDirectory());
    }

    internal void CleanupDetachedShadow(string? shadow)
    {
        if (shadow is null) return;
        try
        {
            if (_shadowCleanupRoot is null)
            {
                Directory.Delete(shadow, true);
            }
            else if (DeferredShadowCleanup.DeleteOrStage(_shadowCleanupRoot, shadow) is { } pending)
            {
                _onShadowCleanupPending?.Invoke();
                BotLog.Warning($"影子 DLL 清理失败，已登记到 {pending}，建议重启宿主；下次启动将重试清理。");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _onShadowCleanupPending?.Invoke();
            BotLog.Warning($"影子 DLL 清理或登记失败: {shadow} - {ex.Message}，建议重启宿主。");
        }
    }
}

/// <summary>
///     插件 ALC：
///     1. 解析 SDK、插件契约和 Avalonia 这类共享程序集时优先走共享解析器，保证类型同一性；
///     2. 否则使用 <see cref="AssemblyDependencyResolver" /> 按 plugin 自己的 deps.json 解析（让 plugin 能加载到自己的依赖，例如 Avalonia 全家桶）；
///     3. 仍然找不到时返回 null，fallback 到 Default ALC（共用 SDK / Model 等）。
/// </summary>
internal sealed class PluginAssemblyLoadContext : AssemblyLoadContext
{
    private readonly PluginDependencyLayout _dependencyLayout;
    private readonly AssemblyDependencyResolver _depsResolver;
    private readonly SharedAssemblyResolver? _shared;

    public PluginAssemblyLoadContext(
        string dllPath,
        bool isCollectible,
        SharedAssemblyResolver? shared,
        PluginDependencyLayout dependencyLayout)
        : base(dllPath, isCollectible)
    {
        _shared = shared;
        _dependencyLayout = dependencyLayout;
        _depsResolver = new AssemblyDependencyResolver(dllPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (_shared?.TryResolve(assemblyName) is { } sharedAsm) return sharedAsm;

        var resolvedPath = _depsResolver.ResolveAssemblyToPath(assemblyName);
        return !string.IsNullOrEmpty(resolvedPath) ? LoadFromAssemblyPath(resolvedPath) : null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var resolvedPath = _depsResolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        if (!string.IsNullOrEmpty(resolvedPath)) return LoadUnmanagedDllFromPath(resolvedPath);

        if (_dependencyLayout.ResolveNativeAsset(unmanagedDllName) is { } downloadedPath)
            return LoadUnmanagedDllFromPath(downloadedPath);

        return IntPtr.Zero;
    }
}

internal static class ReloadShadow
{
    /// <summary>重载快照只复制加载需要的文件；组件放在自己目录里的数据（会话、缓存、日志）可能被正在运行的实例锁住，也可能很大。</summary>
    internal static bool IsLoadFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".pdb", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".so", StringComparison.OrdinalIgnoreCase) ||
               (path.Contains(".so.", StringComparison.OrdinalIgnoreCase) && PluginNativeBundle.LibraryName().IsMatch(Path.GetFileName(path))) ||
               extension.Equals(".dylib", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase);
    }
}
