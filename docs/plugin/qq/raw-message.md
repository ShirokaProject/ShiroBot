# 原始消息调试（IQRawMessageApi）

命名空间：`ShiroBot.Model.QQ`。

```csharp
var api = Context.GetAdapterExtension<IQRawMessageApi>();
if (api is null) return;
```

未实现的方法抛出 `NotSupportedException`；调用还受平台权限和参数约束。

需要 ShiroBot／SDK 1.0.7（QQ Model ABI `1.4.0.0`）。返回 `string?`，文本格式由适配器决定，供展示和日志使用。
Model 不定义 Proto 类型、schema 或解码器；插件不应依赖调试文本格式解析业务数据。
Lagrange 返回 NT Msg 字段转储及完整原文 Base64，解码失败时仍保留 Base64。
Lagrange 优先使用当前实例最近 4096 条缓存，再查群聊／私聊历史，不下载媒体。临时会话仅支持缓存，未缓存时抛出 `NotSupportedException`。
完整示例见[读取原始消息调试文本](../qq-model#读取原始消息调试文本)。

## GetRawMessageAsync

获取适配器生成的原始消息调试文本；没有可用数据时返回 null，不支持的场景抛出 NotSupportedException。

```csharp
Task<string?> GetRawMessageAsync(
    QMessageScene scene,
    string peerId,
    string messageId,
    CancellationToken cancellationToken = default
);
```

### 参数

| 参数 | C# 类型 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `scene` | `QMessageScene` | `必传` | 好友、群或临时会话场景。 |
| `peerId` | `string` | `必传` | 消息来源会话 ID，与 scene 对应。 |
| `messageId` | `string` | `必传` | 当前会话内待查询的消息 ID。 |
| `cancellationToken` | `CancellationToken` | `default` | 取消令牌；默认不主动取消。 |

### 返回

`Task<string?>`。返回供展示和日志使用的调试字符串；没有可用数据时为 null。

## 相关类型

见[模型、消息段与事件类型](./types)。完整声明中的 `required` 字段创建对象时必须填写；`?` 表示可空。
