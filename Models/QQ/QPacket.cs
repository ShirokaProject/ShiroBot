namespace ShiroBot.Model.QQ;

/// <summary>可选的 QQ 原始请求能力，由当前适配器实例使用已登录会话执行。</summary>
public interface IQPacketApi
{
    /// <summary>发送已编码的请求体并返回原始响应。调用完成前不得修改请求体。</summary>
    Task<QPacketResponse> SendPacketAsync(QPacketRequest request, CancellationToken cancellationToken = default);
}

public sealed class QPacketRequest
{
    public QPacketRequest(string command, ReadOnlyMemory<byte> payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        Command = command;
        Payload = payload;
    }

    public string Command { get; }
    public ReadOnlyMemory<byte> Payload { get; }
}

public sealed class QPacketResponse(ReadOnlyMemory<byte> payload)
{
    public ReadOnlyMemory<byte> Payload { get; } = payload;
    public int? Sequence { get; init; }

    /// <summary>QQ 传输层返回码，0 表示成功。</summary>
    public int RetCode { get; init; }

    public string? Extra { get; init; }
}
