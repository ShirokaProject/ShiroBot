using ShiroBot.SDK.Core;

namespace ShiroBot.Plugins;

internal sealed record PluginProbeInfo(
    string TypeFullName,
    string Id,
    string Name,
    string Version,
    string? Description,
    string? Author,
    PluginCategory Category,
    string? GithubRepo,
    bool IsPluginSingleFile,
    IReadOnlyList<string> SharedAssemblies,
    IReadOnlyList<string> Dependencies,
    int Priority = BotPluginAttribute.DefaultPriority,
    IReadOnlyList<string>? Models = null,
    bool DependencyOnly = false);
