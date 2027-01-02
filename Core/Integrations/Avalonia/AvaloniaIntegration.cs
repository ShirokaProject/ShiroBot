using System.Reflection;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Skia;
using Avalonia.Styling;
using Avalonia.Threading;
using ShiroBot.AvaloniaSdk;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Integrations.Avalonia;

/// <summary>
///     Avalonia 渲染集成模块。宿主启动时准备渲染上下文，首次渲染时启动 dispatcher，
///     关闭时调用 <see cref="Shutdown" />。整个进程只允许一个 Avalonia 实例。
///     宿主把返回的 <see cref="IAvaloniaRenderContext" /> 通过 BotContext.AttachRenderer 暴露给所有插件。
/// </summary>
public static class AvaloniaIntegration
{
    private static readonly Lock Lock = new();
    private static AvaloniaHostBootstrapper? _bootstrap;
    private static AxamlRenderer? _renderer;
    private static string _themeMode = "Light";

    internal static IAvaloniaRenderContext PrepareRenderer(string? themeMode)
    {
        lock (Lock)
        {
            _themeMode = NormalizeThemeMode(themeMode);
            // Bitmap decoding is supported before the first render. The application,
            // Fluent resources, system fonts and dispatcher are needed only to render.
            if (_renderer is not null)
            {
                return _renderer;
            }

            {
                SkiaPlatform.Initialize();
                _renderer = new AxamlRenderer();
            }

            return _renderer;
        }
    }

    internal static void EnsureInitialized()
    {
        lock (Lock)
        {
            if (_bootstrap is null && Application.Current is null)
                _bootstrap = AvaloniaHostBootstrapper.Start();
        }
    }

    /// <summary>
    ///     启动 Avalonia headless dispatcher 并返回渲染上下文。重复调用返回同一实例。
    /// </summary>
    public static IAvaloniaRenderContext Initialize(string? themeMode = null)
    {
        lock (Lock)
        {
            if (!string.IsNullOrWhiteSpace(themeMode)) _themeMode = NormalizeThemeMode(themeMode);

            if (_renderer is not null)
            {
                EnsureInitialized();
                ApplyThemeMode();
                return _renderer;
            }

            _bootstrap = AvaloniaHostBootstrapper.Start();
            _renderer = new AxamlRenderer();
            ApplyThemeMode();
            return _renderer;
        }
    }

    public static void SetThemeMode(string? themeMode)
    {
        lock (Lock)
        {
            if (!string.IsNullOrWhiteSpace(themeMode)) _themeMode = NormalizeThemeMode(themeMode);

            ApplyThemeMode();
        }
    }

    /// <summary>
    ///     Removes what Avalonia's process-wide caches hold for a plugin's types, so its collectible assembly can be
    ///     released. Avalonia lives in the default context and caches property metadata per control type
    ///     (<c>AvaloniaProperty._metadataCache</c>) and registrations per owner type (<see cref="AvaloniaPropertyRegistry" />);
    ///     rendering any control defined in a plugin once leaves its <see cref="Type" /> there for good otherwise.
    ///     Call it after the plugin's code has stopped, so no render fills the caches again. Best effort: rendering
    ///     must not depend on it, and a newer Avalonia that renames these fields only leaves the assembly resident.
    /// </summary>
    internal static void ReleasePluginAssembly(Assembly? assembly)
    {
        if (assembly is null || Application.Current is null) return;

        try
        {
            if (assembly.GetName().Name is { } name) AssetLoader.InvalidateAssemblyCache(name);
        }
        catch
        {
            // Best effort, as below.
        }

        try
        {
            if (Dispatcher.UIThread.CheckAccess()) ReleasePropertyCaches(assembly);
            else Dispatcher.UIThread.Invoke(() => ReleasePropertyCaches(assembly));
        }
        catch
        {
            // Best-effort cleanup for collectible plugin ALCs. Rendering must not depend on this succeeding.
        }
    }

    internal static int ReleasePropertyCaches(Assembly assembly)
    {
        AvaloniaHostBootstrapper.Templates?.Clear();
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            types = [.. e.Types.OfType<Type>()];
        }

        var registry = AvaloniaPropertyRegistry.Instance;
        var allProperties = ReadField<Dictionary<int, AvaloniaProperty>>(registry, "_properties");
        var properties = allProperties?.Values.ToArray() ?? [];
        // Clears the per-type caches and each property's metadata for these types. In Avalonia 12.2 it keeps the
        // types' entries in the _registered/_attached/_direct tables and every property in _properties, so the
        // plugin's own properties (and through their OwnerType, its types) stay reachable; those are removed below.
        registry.UnregisterByModule(types);

        var removed = 0;
        foreach (var property in properties)
        {
            removed += RemoveKeys(ReadField<Dictionary<Type, AvaloniaPropertyMetadata>>(property, "_metadata"));
            removed += RemoveKeys(ReadField<Dictionary<Type, AvaloniaPropertyMetadata>>(property, "_metadataCache"));
        }

        foreach (var table in new[] { "_registered", "_attached", "_direct" })
        {
            if (ReadField<Dictionary<Type, Dictionary<int, AvaloniaProperty>>>(registry, table) is not { } byType) continue;
            removed += RemoveKeys(byType);
            foreach (var owned in byType.Values) removed += RemoveOwned(owned);
        }

        if (allProperties is not null) removed += RemoveOwned(allProperties);
        return removed;

        bool IsPlugin(Type type) => type.Assembly == assembly;

        int RemoveKeys<TValue>(Dictionary<Type, TValue>? table)
        {
            if (table is null) return 0;
            var keys = table.Keys.Where(IsPlugin).ToArray();
            foreach (var key in keys) table.Remove(key);
            return keys.Length;
        }

        // Properties a plugin type owns, e.g. its StyledProperty or an attached property it registered on a host type.
        int RemoveOwned(Dictionary<int, AvaloniaProperty> table)
        {
            var ids = table.Where(pair => IsPlugin(pair.Value.OwnerType)).Select(pair => pair.Key).ToArray();
            foreach (var id in ids) table.Remove(id);
            return ids.Length;
        }
    }

    private static T? ReadField<T>(object target, string name) where T : class
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
            if (type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is { } field)
                return field.GetValue(target) as T;
        return null;
    }

    /// <summary>
    ///     关停 Avalonia dispatcher。Avalonia 静态状态无法干净卸载，仅做尽力而为的资源释放。
    /// </summary>
    public static void Shutdown()
    {
        lock (Lock)
        {
            _bootstrap?.Dispose();
            _bootstrap = null;
            _renderer = null;
        }
    }

    private static ThemeVariant ResolveThemeVariant(string? themeMode = null)
    {
        var mode = NormalizeThemeMode(themeMode ?? _themeMode);
        return mode switch
        {
            "dark" => ThemeVariant.Dark,
            "auto" => IsDarkByClock() ? ThemeVariant.Dark : ThemeVariant.Light,
            _ => ThemeVariant.Light
        };
    }

    private static void ApplyThemeMode()
    {
        if (Application.Current is null) return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ApplyThemeMode);
            return;
        }

        Application.Current.RequestedThemeVariant = ResolveThemeVariant();
    }

    internal static void ApplyRenderTheme(RenderTheme theme)
    {
        if (Application.Current is null) return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyRenderTheme(theme));
            return;
        }

        Application.Current.RequestedThemeVariant = ResolveRenderThemeVariant(theme);
    }

    private static ThemeVariant ResolveRenderThemeVariant(RenderTheme theme)
    {
        return theme switch
        {
            RenderTheme.Dark => ThemeVariant.Dark,
            // Auto follows the host setting; the host's Auto mode resolves by the clock.
            RenderTheme.Auto => ResolveThemeVariant(),
            _ => ThemeVariant.Light
        };
    }

    private static string NormalizeThemeMode(string? themeMode)
    {
        var value = (themeMode ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(value)) return "Light";

        return value.ToLowerInvariant() switch
        {
            "dark" => "dark",
            // "system" was written by older dashboards for the clock-based Auto mode.
            "auto" or "system" => "auto",
            _ => "light"
        };
    }

    private static bool IsDarkByClock()
    {
        var hour = DateTime.Now.Hour;
        return hour is >= 18 or < 6;
    }
}
