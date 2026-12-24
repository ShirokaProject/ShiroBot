namespace ShiroBot.SDK.Core;

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class BotPluginAttribute(string id) : Attribute
{
    /// <summary>The priority of plugins that declare none, including those built before priorities existed.</summary>
    public const int DefaultPriority = 2;

    public string Id { get; } = id;

    public string Name { get; init; } = id;

    public string Version { get; init; } = "1.0.0";
    public string? Description { get; init; }
    public string? Author { get; init; }
    public PluginCategory Category { get; init; } = PluginCategory.Other;
    public string? GithubRepo { get; init; }
    public bool IsPluginSingleFile { get; init; }

    /// <summary>
    ///     Semicolon-separated Model contract assemblies this plugin uses, such as "ShiroBot.Model.QQ".
    ///     They are shared with the host and adapters; a DLL shipped beside the plugin is loaded into the Default ALC
    ///     when the host does not provide it yet.
    /// </summary>
    public string? SharedAssemblies { get; init; }

    /// <summary>
    ///     Platforms this plugin supports for discovery: an empty array (<c>[]</c>) declares a general plugin that
    ///     works on all platforms (even when referencing a Model assembly for optional extensions), platform short
    ///     names such as <c>[BotPlatform.QQ, BotPlatform.Telegram]</c> limit it to those platforms, and
    ///     <see langword="null" /> leaves it undeclared so catalogs fall back to assembly reference inference.
    ///     Custom adapters can supply their own short names alongside <see cref="BotPlatform"/> constants.
    /// </summary>
    public string[]? Models { get; init; }

    /// <summary>
    ///     When <see langword="true" />, this plugin mainly provides services for other plugins (such as Playground)
    ///     and is grouped separately from platform plugins in catalogs.
    /// </summary>
    public bool DependencyOnly { get; init; }

    /// <summary>
    ///     Semicolon-separated plugin IDs that must be loaded before this plugin.
    /// </summary>
    public string? Dependencies { get; init; }

    /// <summary>
    ///     Dispatch order for events: smaller values run first, and plugins sharing a value run in parallel.
    ///     Once a plugin marks an event handled (see <see cref="ShiroBot.SDK.Plugin.BotEventHandling" />),
    ///     plugins with a larger value no longer receive it. Owners can override it per plugin.
    /// </summary>
    public int Priority { get; init; } = DefaultPriority;
}