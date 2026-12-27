using ShiroBot.Configuration;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Plugins;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using ShiroBot.Terminal;

namespace ShiroBot.Hosting.Events;

internal sealed class HostEventDispatcher(
    Lock pluginLifecycleLock,
    ReplySubscriptionManager replySubscriptions,
    HostRuntimeState runtimeState,
    HostLogHub logHub,
    Func<bool>? showIds = null,
    PluginRouteConfig? routePolicy = null,
    MessageActivityStore? messageActivity = null)
{
    private readonly List<LoadedPluginHandle> _directMessageBroadcastHandlers = [];

    private readonly Dictionary<string, List<LoadedPluginHandle>> _directMessageExactHandlers =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly List<(string Prefix, LoadedPluginHandle Plugin)> _directMessagePrefixHandlers = [];
    private readonly Dictionary<Type, List<LoadedPluginHandle>> _eventHandlers = [];
    private readonly List<LoadedPluginHandle> _groupMessageBroadcastHandlers = [];

    private readonly Dictionary<string, List<LoadedPluginHandle>> _groupMessageExactHandlers =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly List<(string Prefix, LoadedPluginHandle Plugin)> _groupMessagePrefixHandlers = [];

    private readonly TaskCompletionSource _initialPluginsReady = new(
        TaskCreationOptions.RunContinuationsAsynchronously);

    internal TimeSpan PriorityLevelTimeout { get; init; } = TimeSpan.FromSeconds(5);
    internal Func<MessageEvent, bool>? TryHandleOwnerCommand { get; set; }

    public void RegisterPlugin(LoadedPluginHandle pluginHandle)
    {
        lock (pluginLifecycleLock)
        {
            var subscribed = pluginHandle.SubscribesTo(typeof(MessageEvent));

            RegisterMessageRoutes(
                pluginHandle,
                subscribed,
                pluginHandle.GroupMessageRoutes,
                pluginHandle.HandlesGroupMessagesViaBroadcast,
                _groupMessageBroadcastHandlers,
                _groupMessageExactHandlers,
                _groupMessagePrefixHandlers);

            RegisterMessageRoutes(
                pluginHandle,
                subscribed,
                pluginHandle.DirectMessageRoutes,
                pluginHandle.HandlesDirectMessagesViaBroadcast,
                _directMessageBroadcastHandlers,
                _directMessageExactHandlers,
                _directMessagePrefixHandlers);

            RegisterEventHandlers(pluginHandle);
        }
    }

    public void UnregisterPlugin(LoadedPluginHandle pluginHandle)
    {
        lock (pluginLifecycleLock)
        {
            _groupMessageBroadcastHandlers.Remove(pluginHandle);
            _directMessageBroadcastHandlers.Remove(pluginHandle);
            RemoveRoutes(_groupMessageExactHandlers, _groupMessagePrefixHandlers, pluginHandle);
            RemoveRoutes(_directMessageExactHandlers, _directMessagePrefixHandlers, pluginHandle);

            foreach (var handlers in _eventHandlers.Values) handlers.Remove(pluginHandle);
        }
    }

    public async Task PublishAsync(BotEvent message)
    {
        await _initialPluginsReady.Task.ConfigureAwait(false);
        await (message switch
        {
            MessageEvent { IsDirect: false } groupMessage => PublishMessageAsync("群消息", groupMessage),
            MessageEvent directMessage => PublishMessageAsync("私聊消息", directMessage),
            _ => DispatchAsync(GetEventDisplayName(message), message, Snapshot(message.GetType()),
                (_, handler) => handler.OnEventAsync(message))
        }).ConfigureAwait(false);
    }

    /// <summary>Completes once the startup plugin load has finished, successfully or not.</summary>
    internal Task InitialPluginsReady => _initialPluginsReady.Task;

    internal void MarkInitialPluginsReady()
    {
        _initialPluginsReady.TrySetResult();
    }

    private async Task PublishMessageAsync(
        string eventName,
        MessageEvent message)
    {
        runtimeState.RecordIncomingMessage();
        messageActivity?.RecordIncoming(message);
        if (message.IsDirect && TryHandleOwnerCommand?.Invoke(message) == true)
        {
            message.MarkHandled();
            LogIncoming(eventName, message);
            return;
        }

        // A reply that answered a subscription (e.g. confirming an owner notification) counts as handled at the
        // default priority: ordinary plugins still see it, fallbacks such as AI chat do not.
        var replied = await replySubscriptions.PublishAsync(message).ConfigureAwait(false);
        var handledAbove = replied ? BotPluginAttribute.DefaultPriority : int.MaxValue;
        if (routePolicy is null || !routePolicy.HasMessagePrefixRequirements())
        {
            await DispatchAsync(eventName, message, MatchMessageHandlers(message, message.IsDirect),
                (_, handler) => handler.OnEventAsync(message), handledAbove).ConfigureAwait(false);
            return;
        }

        var deliveries = new Dictionary<LoadedPluginHandle, MessageEvent>();
        var mentionsSelf = !string.IsNullOrWhiteSpace(message.SelfId) && message.HasMention(message.SelfId);
        var commandViews =
            new Dictionary<string, (bool Stripped, MessageEvent? Command, MessageEvent Dispatch)>(StringComparer.Ordinal);
        foreach (var prefix in new HashSet<string>(routePolicy.GetMessagePrefixes(), StringComparer.Ordinal))
        {
            var stripped = MessageTriggerPrefix.Strip(message, prefix);
            var command = stripped ?? (mentionsSelf ? message : null);
            commandViews[prefix] = (stripped is not null, command, MessageCommandPrefix.CreateDispatchView(message, command));
        }

        // A plugin may accept several prefixes: the longest one the message starts with decides its view, falling back
        // to its first prefix (an @-mention, or no command at all).
        var pluginPrefixes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? PrefixFor(LoadedPluginHandle plugin)
        {
            if (pluginPrefixes.TryGetValue(plugin.Name, out var chosen)) return chosen;
            chosen = null;
            if (routePolicy.RequiresMessagePrefix(plugin.Name))
            {
                var prefixes = routePolicy.GetPluginPrefixes(plugin.Name);
                chosen = prefixes.FirstOrDefault(prefix => commandViews.TryGetValue(prefix, out var view) && view.Stripped)
                         ?? prefixes.FirstOrDefault();
            }

            return pluginPrefixes[plugin.Name] = chosen;
        }

        foreach (var plugin in MatchMessageHandlers(message, message.IsDirect))
        {
            if (PrefixFor(plugin) is not { } prefix || !commandViews.TryGetValue(prefix, out var view))
            {
                deliveries[plugin] = message;
                continue;
            }

            // A prefix the owner chose for this plugin means it should not answer on its own: without the prefix (or
            // an @ to the bot) it gets nothing, not even its link detection or listen-to-everything routes. The global
            // prefix only gates commands, so such plugins keep working when one is set for everyone.
            if (view.Command is null && routePolicy.GetPrefixMode(plugin.Name) == "required") continue;
            deliveries[plugin] = view.Dispatch;
        }

        foreach (var (prefix, view) in commandViews)
        {
            if (view.Command is null) continue;
            foreach (var plugin in MatchMessageHandlers(view.Command, view.Command.IsDirect))
                if (string.Equals(PrefixFor(plugin), prefix, StringComparison.Ordinal))
                    deliveries[plugin] = view.Dispatch;
        }

        await DispatchAsync(eventName, message, [.. deliveries.Keys],
            (plugin, handler) => handler.OnEventAsync(deliveries[plugin]), handledAbove).ConfigureAwait(false);
    }

    private void RegisterEventHandlers(LoadedPluginHandle pluginHandle)
    {
        foreach (var eventType in pluginHandle.SubscribedEventTypes)
        {
            if (eventType == typeof(MessageEvent)) continue;

            if (!typeof(BotEvent).IsAssignableFrom(eventType)) continue;

            if (!_eventHandlers.TryGetValue(eventType, out var handlers))
            {
                handlers = [];
                _eventHandlers[eventType] = handlers;
            }

            handlers.Add(pluginHandle);
        }
    }

    private static void RegisterMessageRoutes(
        LoadedPluginHandle pluginHandle,
        bool subscribed,
        IReadOnlyList<MessageRouteDescriptor> routes,
        bool requiresBroadcast,
        List<LoadedPluginHandle> broadcastBucket,
        Dictionary<string, List<LoadedPluginHandle>> exactBucket,
        List<(string Prefix, LoadedPluginHandle Plugin)> prefixBucket)
    {
        if (!subscribed) return;

        if (requiresBroadcast) broadcastBucket.Add(pluginHandle);

        foreach (var route in routes)
            switch (route.MatchType)
            {
                case MessageRouteMatchType.All:
                    broadcastBucket.Add(pluginHandle);
                    break;
                case MessageRouteMatchType.Exact:
                    RegisterExact(exactBucket, route.Pattern!, pluginHandle);
                    break;
                case MessageRouteMatchType.Prefix:
                    prefixBucket.Add((route.Pattern!, pluginHandle));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(routes), route.MatchType,
                        "Unknown message route match type.");
            }

        if (!requiresBroadcast && routes.Count == 0) broadcastBucket.Add(pluginHandle);
    }

    private static void RegisterExact(
        Dictionary<string, List<LoadedPluginHandle>> bucket,
        string key,
        LoadedPluginHandle pluginHandle)
    {
        if (!bucket.TryGetValue(key, out var handlers))
        {
            handlers = [];
            bucket[key] = handlers;
        }

        handlers.Add(pluginHandle);
    }

    private static void RemoveRoutes(
        Dictionary<string, List<LoadedPluginHandle>> exactBucket,
        List<(string Prefix, LoadedPluginHandle Plugin)> prefixBucket,
        LoadedPluginHandle pluginHandle)
    {
        foreach (var key in exactBucket.Keys.ToArray())
        {
            exactBucket[key].Remove(pluginHandle);
            if (exactBucket[key].Count == 0) exactBucket.Remove(key);
        }

        prefixBucket.RemoveAll(entry => ReferenceEquals(entry.Plugin, pluginHandle));
    }

    private LoadedPluginHandle[] Snapshot(Type eventType)
    {
        lock (pluginLifecycleLock)
        {
            return
            [
                .. _eventHandlers
                    .Where(entry => entry.Key.IsAssignableFrom(eventType))
                    .SelectMany(entry => entry.Value)
                    .Distinct()
            ];
        }
    }

    private LoadedPluginHandle[] MatchMessageHandlers(MessageEvent message, bool direct)
    {
        lock (pluginLifecycleLock)
        {
            return direct
                ? MatchMessageHandlers(
                    message.GetPlainText().Trim(),
                    _directMessageBroadcastHandlers,
                    _directMessageExactHandlers,
                    _directMessagePrefixHandlers)
                : MatchMessageHandlers(
                    message.GetPlainText().Trim(),
                    _groupMessageBroadcastHandlers,
                    _groupMessageExactHandlers,
                    _groupMessagePrefixHandlers);
        }
    }

    private static LoadedPluginHandle[] MatchMessageHandlers(
        string text,
        List<LoadedPluginHandle> broadcastHandlers,
        Dictionary<string, List<LoadedPluginHandle>> exactHandlers,
        List<(string Prefix, LoadedPluginHandle Plugin)> prefixHandlers)
    {
        var matches = new HashSet<LoadedPluginHandle>(broadcastHandlers);

        if (exactHandlers.TryGetValue(text, out var exactMatchHandlers))
            foreach (var handler in exactMatchHandlers)
                matches.Add(handler);

        foreach (var (prefix, plugin) in prefixHandlers)
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                matches.Add(plugin);

        return [.. matches];
    }

    private void LogIncoming(string eventName, BotEvent message)
    {
        var recordedText = $"收到{eventName} {Describe(message, true)}";
        logHub.Record("system", "log", recordedText);
        ConsoleOutput.WriteTerminalOnly("log", showIds?.Invoke() ?? false
            ? recordedText
            : $"收到{eventName} {Describe(message, false)}");
    }

    /// <summary>
    ///     Runs handlers in ascending <see cref="LoadedPluginHandle.Priority" />, each priority in parallel. Once a plugin
    ///     marks the event handled, larger priorities are skipped. A priority still running after
    ///     <see cref="PriorityLevelTimeout" /> no longer holds back the next one; the call still waits for every handler.
    /// </summary>
    private async Task DispatchAsync(
        string eventName,
        BotEvent message,
        LoadedPluginHandle[] handlers,
        Func<LoadedPluginHandle, IBotEventSubscriber, Task> dispatch,
        int handledAbove = int.MaxValue)
    {
        LogIncoming(eventName, message);
        if (handlers.Length == 0) return;

        var groupId = ExtractGroupId(message);
        var levels = handlers
            .Where(plugin => plugin.AllowsGroup(groupId))
            .GroupBy(plugin => plugin.Priority)
            .OrderBy(level => level.Key)
            .ToArray();
        // The mark is per event instance; one set before dispatch (by a reply subscription) is not a plugin's.
        var markedBefore = message.IsHandled();
        var running = new List<Task>();

        for (var i = 0; i < levels.Length; i++)
        {
            var level = levels[i];
            if (level.Key > handledAbove)
            {
                var skipped = string.Join("、", levels[i..].SelectMany(remaining => remaining).Select(plugin => plugin.Name));
                var handledBy = message.GetHandledBy();
                var source = string.IsNullOrWhiteSpace(handledBy)
                    ? $"优先级 {handledAbove}"
                    : $"插件 {handledBy}（优先级 {handledAbove}）";
                logHub.Record("system", "log", $"{eventName}已由{source}处理，跳过后续插件: {skipped}");
                break;
            }

            var tasks = level.Select(plugin => DispatchToPluginAsync(plugin, message, handler => dispatch(plugin, handler)))
                .ToArray();
            running.AddRange(tasks);
            if (i == levels.Length - 1) break;

            var all = Task.WhenAll(tasks);
            if (await Task.WhenAny(all, Task.Delay(PriorityLevelTimeout)).ConfigureAwait(false) != all)
            {
                var slow = string.Join("、",
                    level.Where((_, index) => !tasks[index].IsCompleted).Select(plugin => plugin.Name));
                var warning =
                    $"优先级 {level.Key} 的插件 {slow} 处理{eventName}超过 {PriorityLevelTimeout.TotalSeconds:0} 秒，继续分发给后续插件。";
                logHub.Record("system", "warning", warning);
                ConsoleOutput.WriteTerminalOnly("warning", warning);
            }

            if (!markedBefore && message.IsHandled()) handledAbove = Math.Min(handledAbove, level.Key);
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

    private async Task DispatchToPluginAsync(
        LoadedPluginHandle plugin,
        BotEvent message,
        Func<IBotEventSubscriber, Task> dispatch)
    {
        using var handlerScope = BotEventHandling.EnterHandlerScope(plugin.Name);
        using var messageScope = message is MessageEvent incoming ? ActiveMessageDispatch.Enter(incoming) : null;
        try
        {
            await plugin.DispatchAsync(dispatch);
        }
        catch (Exception ex)
        {
            var errorMessage = $"插件功能执行失败: {plugin.Name} - {ex.Message}";
            logHub.Record(plugin.Name, "error", errorMessage);
            ConsoleOutput.WriteTerminalOnly("error", errorMessage);
            runtimeState.RecordEvent(errorMessage, "error");
        }
    }

    private static string? ExtractGroupId(BotEvent evt)
    {
        return evt switch
        {
            MessageEvent { IsDirect: false } message => message.Channel.Id,
            MemberJoinedEvent e => e.Channel.Id,
            MemberLeftEvent e => e.Channel.Id,
            MessageEditedEvent { IsDirect: false } e => e.Channel.Id,
            MessageDeletedEvent { Channel.Type: not ChannelType.Direct } e => e.Channel.Id,
            PlatformEvent { Channel: { Type: not ChannelType.Direct } channel } => channel.Id,
            _ => null
        };
    }

    internal static string Describe(BotEvent evt, bool showId = false)
    {
        return evt switch
        {
            MessageEvent { IsDirect: false } message =>
                $"{Display(message.Channel.Name, message.Channel.Id, showId)} {Display(message.Member?.DisplayName ?? message.Sender.Name, message.Sender.Id, showId)}发送: {FormatMessageSegments(message.Segments)}",
            MessageEvent message =>
                $"{Display(message.Sender.Name, message.Sender.Id, showId)}发送: {FormatMessageSegments(message.Segments)}",
            MessageEditedEvent { IsDirect: false } e =>
                $"{Display(e.Channel.Name, e.Channel.Id, showId)} {Display(e.Member?.DisplayName ?? e.Sender.Name, e.Sender.Id, showId)}编辑消息: {FormatMessageSegments(e.Segments)}",
            MessageEditedEvent e =>
                $"{Display(e.Sender.Name, e.Sender.Id, showId)}编辑消息: {FormatMessageSegments(e.Segments)}",
            MessageDeletedEvent e => $"{e.Channel.Id} 中消息 {e.MessageId} 被撤回",
            MemberJoinedEvent e => $"用户 {e.UserId} 加入 {e.Channel.Id}",
            MemberLeftEvent e => $"用户 {e.UserId} 离开 {e.Channel.Id}",
            FriendRequestEvent e => $"用户 {e.UserId} 发来好友请求: {e.Comment}",
            GuildInviteEvent e => $"用户 {e.InviterId} 邀请机器人加入 {e.GuildId}",
            BotOfflineEvent e => $"机器人离线: {e.Reason}",
            PlatformEvent e => $"[{e.Platform}:{e.Kind}]" +
                               (e.Channel is null
                                   ? string.Empty
                                   : $" @{Display(e.Channel.Name, e.Channel.Id, showId)}"),
            _ => evt.GetType().Name
        };
    }

    private static string Display(string? name, string id, bool showId)
    {
        return string.IsNullOrWhiteSpace(name) || name == id ? id : showId ? $"{name}({id})" : name;
    }

    internal static string FormatMessageSegments(IReadOnlyList<MessageSegment> segments)
    {
        var parts = segments.Select(segment => segment switch
        {
            TextSegment text => text.Text,
            MarkdownSegment markdown => string.IsNullOrWhiteSpace(markdown.PlainTextFallback)
                ? markdown.Content
                : markdown.PlainTextFallback,
            CardSegment card => string.IsNullOrWhiteSpace(card.Title) ? "[卡片]" : $"[卡片: {card.Title}]",
            ImageSegment image => $"[图片: {image.Uri}]",
            VideoSegment video => $"[视频: {video.Uri}]",
            AudioSegment audio => string.IsNullOrWhiteSpace(audio.Transcript)
                ? $"[语音: {audio.Uri}]"
                : $"[语音: {audio.Uri} 「{audio.Transcript}」]",
            FileSegment file => $"[文件: {file.FileName ?? file.Uri}]",
            MentionSegment mention => $"[@{mention.DisplayName ?? mention.UserId}]",
            MentionAllSegment => "[@全体成员]",
            EmojiSegment emoji => $"[表情: {emoji.Name ?? emoji.Id}]",
            QuoteSegment quote =>
                $"[回复: {(string.IsNullOrWhiteSpace(quote.Preview) ? quote.MessageId : quote.Preview)}]",
            RawSegment raw => $"[{raw.Platform}:{raw.Kind}]",
            _ => $"<{segment.GetType().Name}>"
        });

        return string.Concat(parts).Replace("\r", "\\r").Replace("\n", "\\n");
    }

    private static string GetEventDisplayName(BotEvent evt)
    {
        return evt switch
        {
            MessageEditedEvent => "消息编辑",
            MessageDeletedEvent => "消息撤回",
            MemberJoinedEvent => "成员加入",
            MemberLeftEvent => "成员离开",
            FriendRequestEvent => "好友请求",
            GuildInviteEvent => "群邀请",
            BotOfflineEvent => "机器人离线",
            PlatformEvent e => $"平台事件({e.Kind})",
            _ => evt.GetType().Name
        };
    }
}
