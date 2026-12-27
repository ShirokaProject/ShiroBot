using ShiroBot.Configuration;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Hosting.Context;

/// <summary>An owner's quote-reply to a notification, with a way to answer in the same chat.</summary>
internal sealed record OwnerReply(UserReference Owner, string Text, Func<string, Task> RespondAsync);

/// <summary>Handles a reply; returns true once the notification is resolved, which ends it for every owner.</summary>
internal delegate Task<bool> OwnerReplyHandler(OwnerReply reply);

/// <summary>What a notification is about; each kind but <see cref="General" /> has its own switch in [notifications].</summary>
internal enum OwnerNotificationKind
{
    /// <summary>Not tied to a kind, e.g. an automatic update that was interrupted; follows only the master switch.</summary>
    General,
    HostUpdate,
    PluginUpdate,
    AdapterUpdate,
    NewLogin
}

/// <summary>Sends a notification to the owners, optionally accepting replies.</summary>
internal delegate Task OwnerNotify(string text, OwnerReplyHandler? onReply, CancellationToken cancellationToken,
    OwnerNotificationKind kind = OwnerNotificationKind.General);

/// <summary>How a test notification went: how many owners got it, and why the others did not.</summary>
internal sealed record OwnerNotificationTestResult(int Sent, IReadOnlyList<string> Failures, string? Problem);

/// <summary>
///     Direct messages to the configured owners about things they should know (updates, failures, restarts, new
///     sign-ins), gated by <see cref="CoreConfig.OwnerNotifications" /> and, per kind, by <see cref="CoreConfig.Notifications" />. A notification can accept quote-replies, e.g. to
///     confirm a pending update.
/// </summary>
internal sealed class OwnerNotifier(BotContext bot, CoreConfig config)
{
    /// <summary>How long a notification accepts replies.</summary>
    internal static readonly TimeSpan ReplyWindow = TimeSpan.FromHours(24);

    public Task NotifyAsync(string text, OwnerReplyHandler? onReply = null,
        CancellationToken cancellationToken = default, OwnerNotificationKind kind = OwnerNotificationKind.General)
    {
        return IsEnabled(kind) ? SendAsync(text, onReply, null, cancellationToken) : Task.CompletedTask;
    }

    /// <summary>Answer only the requesting owner, even with push notifications off. Recheck after a restart.</summary>
    public async Task ReplyToOwnerAsync(UserReference owner, string text, CancellationToken cancellationToken)
    {
        if (!bot.IsOwner(owner)) return;
        try
        {
            var sent = await SendDirectAsync(owner, text, cancellationToken).ConfigureAwait(false);
            if (!sent.IsSuccess) BotLog.Warning($"回复 Owner {owner.ToConfigString()} 失败: {sent.ErrorMessage}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            BotLog.Warning($"回复 Owner {owner.ToConfigString()} 失败: {ex.Message}");
        }
    }

    private Task<SentMessage> SendDirectAsync(UserReference owner, string text, CancellationToken cancellationToken) =>
        bot.Message.SendMessageAsync(new ChannelReference(owner.InstanceId, Channel.Direct(owner.UserId)),
            [new TextSegment(text)], cancellationToken);

    /// <summary>Whether notifications of this kind are sent: the master switch and the kind's own switch are on.</summary>
    public bool IsEnabled(OwnerNotificationKind kind)
    {
        return IsEnabled(config, kind);
    }

    /// <inheritdoc cref="IsEnabled(OwnerNotificationKind)" />
    internal static bool IsEnabled(CoreConfig config, OwnerNotificationKind kind)
    {
        var kinds = config.Notifications;
        return config.OwnerNotifications && kind switch
        {
            OwnerNotificationKind.HostUpdate => kinds.HostUpdates,
            OwnerNotificationKind.PluginUpdate => kinds.PluginUpdates,
            OwnerNotificationKind.AdapterUpdate => kinds.AdapterUpdates,
            OwnerNotificationKind.NewLogin => kinds.NewLogins,
            _ => true
        };
    }

    /// <summary>Sends a test message to every owner, whatever the kinds are set to, and reports who got it.</summary>
    public async Task<OwnerNotificationTestResult> SendTestAsync(CancellationToken cancellationToken = default)
    {
        if (!config.OwnerNotifications)
            return new OwnerNotificationTestResult(0, [], "「推送 Owner 通知」已关闭，打开并保存后再测试。");
        if (bot.OwnerList.Count == 0)
            return new OwnerNotificationTestResult(0, [], "还没有配置 Owner，请先在「权限」里添加 Owner 并保存。");

        var instances = bot.GetAdapterInstances().Select(instance => instance.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var failures = bot.OwnerList.Where(owner => !instances.Contains(owner.InstanceId))
            .Select(owner => $"{owner.ToConfigString()}：适配器实例 {owner.InstanceId} 没有启动").ToList();
        var sent = await SendAsync(
            $"【ShiroBot 测试通知】这是一条测试消息，收到说明 Owner 通知可以正常送达。\n时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}",
            null, failures, cancellationToken).ConfigureAwait(false);
        return new OwnerNotificationTestResult(sent, failures,
            sent == 0 && failures.Count == 0 ? "没有可以送达的 Owner。" : null);
    }

    private async Task<int> SendAsync(string text, OwnerReplyHandler? onReply, List<string>? failures,
        CancellationToken cancellationToken)
    {
        var instances = bot.GetAdapterInstances().Select(instance => instance.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Every owner's copy shares one resolution: the first handled reply ends them all.
        var subscriptions = new List<IReplySubscription>();
        var resolved = 0;
        var sentCount = 0;

        foreach (var owner in bot.OwnerList.Where(owner => instances.Contains(owner.InstanceId)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var sent = await SendDirectAsync(owner, text, cancellationToken).ConfigureAwait(false);

                sentCount++;
                if (onReply is null || sent.Reference is not { } reference) continue;

                lock (subscriptions)
                {
                    subscriptions.Add(bot.Message.SubscribeReply(reference, ReplyWindow, async message =>
                    {
                        if (Volatile.Read(ref resolved) != 0 || message.InstanceId is not { } instanceId) return;
                        var sender = new UserReference(instanceId, message.Sender.Id);
                        if (!bot.IsOwner(sender)) return;
                        var reply = new OwnerReply(sender, message.GetPlainText().Trim(), async answer =>
                        {
                            using (bot.UseInstance(instanceId))
                            {
                                await bot.Message
                                    .ReplyAsync(message, new OutgoingMessage { Segments = [new TextSegment(answer)] },
                                        CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                        });
                        if (!await onReply(reply).ConfigureAwait(false) ||
                            Interlocked.Exchange(ref resolved, 1) != 0) return;
                        lock (subscriptions)
                        {
                            foreach (var subscription in subscriptions) subscription.Dispose();
                        }
                    }, false));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                BotLog.Warning($"通知 Owner {owner.ToConfigString()} 失败: {ex.Message}");
                failures?.Add($"{owner.ToConfigString()}：{ex.Message}");
            }
        }

        return sentCount;
    }
}
