namespace ShiroBot.Model.QQ;

/// <summary>可选的 QQ 原始消息调试能力；文本格式由适配器决定。</summary>
public interface IQRawMessageApi
{
    /// <summary>
    /// 获取消息的原始调试文本，供展示和日志使用，不应依赖其格式解析业务数据。
    /// 没有可用数据时返回 null；不支持的场景抛出 NotSupportedException。
    /// </summary>
    Task<string?> GetRawMessageAsync(QMessageScene scene, string peerId, string messageId,
        CancellationToken cancellationToken = default);
}
