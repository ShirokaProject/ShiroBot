using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Logging;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Hosting.Context;

internal sealed class MessageContext(
    Func<(IMessageService Service, string Platform, string? InstanceId)> getMessageRoute,
    Func<MessageEvent, IDisposable> useMessageSource,
    Func<string, IDisposable> useInstance,
    ReplySubscriptionManager replySubscriptions,
    string ownerId,
    HostLogHub? logHub = null,
    Action<string, Channel, IReadOnlyList<MessageSegment>, SentMessage>? onMessageSent = null) : IMessageContext
{
    public IReplySubscription SubscribeReply(
        MessageReference message,
        TimeSpan duration,
        ReplyMessageHandler handler,
        bool disposeOnReply = true)
    {
        return replySubscriptions.Subscribe(ownerId, message, duration, handler, disposeOnReply);
    }

    public async Task<SentMessage> SendMessageAsync(Channel channel, IReadOnlyList<MessageSegment> segments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(segments);
        cancellationToken.ThrowIfCancellationRequested();
        // Resolve routing before the boundary: selecting a missing instance is a caller error.
        var (service, platform, instanceId) = getMessageRoute();
        var adapterId = instanceId ?? platform;
        try
        {
            var result = await service.SendMessageAsync(channel, segments, cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess)
            {
                MarkActiveDispatchHandled(channel);
                onMessageSent?.Invoke(adapterId, channel, segments, result);
            }
            return result with
            {
                Reference = result.IsSuccess && !string.IsNullOrWhiteSpace(result.MessageId)
                    ? new MessageReference(adapterId, channel, result.MessageId)
                    : null
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Avoid logging message segments, which may contain an entire Base64 file.
            var error = $"适配器发送消息失败: instance={adapterId}, platform={platform}, caller={ownerId}, " +
                        $"channel={channel.Type}:{channel.Id}, {ex.GetType().Name}: {DescribeError(ex)}";
            new ConsoleLogger($"[Adapter:{adapterId}]", logHub).Error(error);
            return new SentMessage(string.Empty)
            {
                IsSuccess = false,
                ErrorMessage = $"适配器 {adapterId} 发送消息失败，详情请查看适配器日志。"
            };
        }
    }

    public async Task<SentMessage> SendMessageAsync(ChannelReference channel, IReadOnlyList<MessageSegment> segments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        using var scope = useInstance(channel.InstanceId);
        return await SendMessageAsync(channel.Channel, segments, cancellationToken).ConfigureAwait(false);
    }

    public MessageCapabilities GetMessageCapabilities(Channel channel)
    {
        return getMessageRoute().Service.GetMessageCapabilities(channel);
    }

    public MessageCapabilities GetMessageCapabilities(ChannelReference channel)
    {
        using var scope = useInstance(channel.InstanceId);
        return GetMessageCapabilities(channel.Channel);
    }

    public MessageSendAssessment AssessMessage(Channel channel, OutgoingMessage message)
    {
        using var scope = SelectReplySource(channel, message);
        return getMessageRoute().Service.AssessMessage(channel, message);
    }

    public MessageSendAssessment AssessMessage(ChannelReference channel, OutgoingMessage message)
    {
        ValidateExplicitTarget(channel, message);
        using var scope = useInstance(channel.InstanceId);
        return AssessMessage(channel.Channel, message);
    }

    public async Task<SentMessage> SendMessageAsync(ChannelReference channel, OutgoingMessage message,
        CancellationToken cancellationToken = default)
    {
        ValidateExplicitTarget(channel, message);
        using var scope = useInstance(channel.InstanceId);
        return await SendMessageAsync(channel.Channel, message, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SentMessage> SendMessageAsync(Channel channel, OutgoingMessage message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        using var scope = SelectReplySource(channel, message);
        var (service, platform, instanceId) = getMessageRoute();
        var adapterId = instanceId ?? platform;
        try
        {
            var result = await service.SendMessageAsync(channel, message, cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess)
            {
                MarkActiveDispatchHandled(channel);
                onMessageSent?.Invoke(adapterId, channel, message.Segments, result);
            }
            return result with
            {
                Reference = result.IsSuccess && !string.IsNullOrWhiteSpace(result.MessageId)
                    ? new MessageReference(adapterId, channel, result.MessageId)
                    : null
            };
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            new ConsoleLogger($"[Adapter:{adapterId}]", logHub).Error(
                $"适配器发送消息失败: instance={adapterId}, caller={ownerId}, {error.GetType().Name}: {DescribeError(error)}");
            return new SentMessage(string.Empty)
                { IsSuccess = false, ErrorMessage = $"适配器 {adapterId} 发送消息失败，详情请查看适配器日志。" };
        }
    }

    public async Task<SentMessage> ReplyAsync(MessageEvent message, OutgoingMessage content,
        CancellationToken cancellationToken = default)
    {
        var result = await SendMessageAsync(message.Channel,
            content with { ReplyTo = message.Reference, ReplyToInteraction = null }, cancellationToken)
            .ConfigureAwait(false);
        if (result.IsSuccess) message.MarkHandled();
        return result;
    }

    public Task<SentMessage> ReplyAsync(InteractionEvent interaction, OutgoingMessage content,
        CancellationToken cancellationToken = default)
    {
        return SendMessageAsync(interaction.Channel ?? throw new ArgumentException("Interaction has no channel."),
            content with { ReplyTo = null, ReplyToInteraction = interaction.Reference }, cancellationToken);
    }

    public async Task DeleteMessageAsync(MessageReference message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var scope = useInstance(message.InstanceId);
        await DeleteMessageAsync(message.Channel, message.MessageId, cancellationToken).ConfigureAwait(false);
    }

    public async Task EditMessageAsync(MessageReference message, OutgoingMessage content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var scope = useInstance(message.InstanceId);
        await EditMessageAsync(message.Channel, message.MessageId, content, cancellationToken).ConfigureAwait(false);
    }

    public async Task PinMessageAsync(MessageReference message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var scope = useInstance(message.InstanceId);
        await PinMessageAsync(message.Channel, message.MessageId, cancellationToken).ConfigureAwait(false);
    }

    public async Task UnpinMessageAsync(MessageReference message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var scope = useInstance(message.InstanceId);
        await UnpinMessageAsync(message.Channel, message.MessageId, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendTypingAsync(ChannelReference channel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        using var scope = useInstance(channel.InstanceId);
        await SendTypingAsync(channel.Channel, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MessageEvent?> GetMessageAsync(MessageReference message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var scope = useInstance(message.InstanceId);
        return await GetMessageAsync(message.Channel, message.MessageId, cancellationToken).ConfigureAwait(false);
    }

    public Task<SentMessage> ReplyAsync(MessageEvent message, params MessageSegment[] segments)
    {
        return SendReplyAsync(message, segments);
    }

    public Task<SentMessage> ReplyAsync(MessageEvent message, string text, params MessageSegment[] additionalSegments)
    {
        return SendReplyAsync(message, [new TextSegment(text), .. additionalSegments]);
    }

    public Task<SentMessage> QuoteReplyAsync(MessageEvent message, params MessageSegment[] segments)
    {
        return SendReplyAsync(message, [new QuoteSegment(message.MessageId), .. segments]);
    }

    public Task<SentMessage> QuoteReplyAsync(MessageEvent message, string text, params MessageSegment[] segments)
    {
        return SendReplyAsync(message, [new QuoteSegment(message.MessageId), new TextSegment(text), .. segments]);
    }

    public Task<SentMessage> ReplyAsync(MessageEvent message, IReadOnlyList<MessageSegment> segments,
        CancellationToken cancellationToken = default)
    {
        return SendReplyAsync(message, segments, cancellationToken);
    }

    public Task<SentMessage> QuoteReplyAsync(MessageEvent message, IReadOnlyList<MessageSegment> segments,
        CancellationToken cancellationToken = default)
    {
        return SendReplyAsync(message, [new QuoteSegment(message.MessageId), .. segments], cancellationToken);
    }

    public Task DeleteMessageAsync(Channel channel, string messageId, CancellationToken cancellationToken = default)
    {
        return getMessageRoute().Service.DeleteMessageAsync(channel, messageId, cancellationToken);
    }

    public Task DeleteMessagesAsync(Channel channel, IReadOnlyList<string> messageIds,
        CancellationToken cancellationToken = default)
    {
        return getMessageRoute().Service.DeleteMessagesAsync(channel, messageIds, cancellationToken);
    }

    public Task EditMessageAsync(Channel channel, string messageId, OutgoingMessage message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return getMessageRoute().Service.EditMessageAsync(channel, messageId, message, cancellationToken);
    }

    public Task PinMessageAsync(Channel channel, string messageId, CancellationToken cancellationToken = default)
    {
        return getMessageRoute().Service.PinMessageAsync(channel, messageId, cancellationToken);
    }

    public Task UnpinMessageAsync(Channel channel, string messageId, CancellationToken cancellationToken = default)
    {
        return getMessageRoute().Service.UnpinMessageAsync(channel, messageId, cancellationToken);
    }

    public Task SendTypingAsync(Channel channel, CancellationToken cancellationToken = default)
    {
        return getMessageRoute().Service.SendTypingAsync(channel, cancellationToken);
    }

    public async Task<MessageEvent?> GetMessageAsync(Channel channel, string messageId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        cancellationToken.ThrowIfCancellationRequested();
        var (service, platform, instanceId) = getMessageRoute();
        var message = await service.GetMessageAsync(channel, messageId, cancellationToken).ConfigureAwait(false);
        return message is null ? null : StampQuerySource(message, platform, instanceId);
    }

    public async Task<IReadOnlyList<MessageEvent>> GetHistoryMessagesAsync(Channel channel,
        string? beforeMessageId = null, int limit = 20, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        cancellationToken.ThrowIfCancellationRequested();
        var (service, platform, instanceId) = getMessageRoute();
        var messages = await service.GetHistoryMessagesAsync(channel, beforeMessageId, limit, cancellationToken)
            .ConfigureAwait(false);
        return [.. messages.Select(message => StampQuerySource(message, platform, instanceId))];
    }

    public Task<string> GetResourceUrlAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        return getMessageRoute().Service.GetResourceUrlAsync(resourceId, cancellationToken);
    }

    private IDisposable? SelectReplySource(Channel channel, OutgoingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.ReplyToInteraction is { } interaction)
            return !new ChannelReference(interaction.InstanceId, channel).Matches(
                new ChannelReference(interaction.InstanceId, interaction.Channel))
                ? throw new ArgumentException("Interaction belongs to another target channel.")
                : useInstance(interaction.InstanceId);
        if (message.ReplyTo is not { } reply) return null;
        return !new ChannelReference(reply.InstanceId, channel).Matches(new ChannelReference(reply.InstanceId,
            reply.Channel))
            ? throw new ArgumentException("ReplyTo must belong to the target channel.")
            : useInstance(reply.InstanceId);
    }

    private static void ValidateExplicitTarget(ChannelReference channel, OutgoingMessage message)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(message);
        if (message.ReplyToInteraction is { } interaction &&
            !new ChannelReference(interaction.InstanceId, interaction.Channel).Matches(channel))
            throw new ArgumentException("Interaction belongs to a different target instance or channel.");
        if (message.ReplyTo is { } reply && !new ChannelReference(reply.InstanceId, reply.Channel).Matches(channel))
            throw new ArgumentException("ReplyTo belongs to a different target instance or channel.");
    }

    private static string DescribeError(Exception exception)
    {
        var message = exception.Message;
        // Some adapters include the input URI in a filesystem exception.
        var base64Index = message.IndexOf("base64:", StringComparison.OrdinalIgnoreCase);
        if (base64Index >= 0) message = message[..base64Index] + "[Base64 内容已省略]";
        const int maxLength = 1024;
        return message.Length > maxLength ? message[..maxLength] + "…" : message;
    }

    private async Task<SentMessage> SendReplyAsync(MessageEvent message, IReadOnlyList<MessageSegment> segments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var scope = useMessageSource(message);
        var result = await SendMessageAsync(message.Channel, segments, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess) message.MarkHandled();
        return result;
    }

    private static void MarkActiveDispatchHandled(Channel targetChannel)
    {
        if (ActiveMessageDispatch.Current is { } incoming &&
            incoming.Channel.Type == targetChannel.Type &&
            string.Equals(incoming.Channel.Id, targetChannel.Id, StringComparison.Ordinal))
            incoming.MarkHandled();
    }

    private static MessageEvent StampQuerySource(MessageEvent message, string platform, string? instanceId)
    {
        return message with
        {
            Platform = platform,
            InstanceId = instanceId ?? throw new InvalidOperationException("Message query has no source instance.")
        };
    }
}

/// <summary>Tracks the incoming message currently being dispatched to a plugin so replies auto-mark it handled.</summary>
internal static class ActiveMessageDispatch
{
    private static readonly AsyncLocal<MessageEvent?> CurrentMessage = new();

    public static MessageEvent? Current => CurrentMessage.Value;

    public static IDisposable Enter(MessageEvent message)
    {
        var previous = CurrentMessage.Value;
        CurrentMessage.Value = message;
        return new Scope(previous);
    }

    private sealed class Scope(MessageEvent? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            CurrentMessage.Value = previous;
        }
    }
}