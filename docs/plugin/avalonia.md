# Avalonia 图片渲染

ShiroBot 在宿主默认加载上下文中统一提供 Avalonia 12.2、SkiaSharp 和 HarfBuzzSharp。Avalonia 控件渲染契约和编译支持由 `ShiroBot.SDK` 提供，插件不应携带另一套运行时副本。

## 引用包

```xml
<ItemGroup>
  <PackageReference Include="ShiroBot.SDK" Version="*" />
</ItemGroup>
```

`ShiroBot.SDK` 会传递 Avalonia 编译类型和 AXAML build targets；运行时程序集由宿主共享。SDK 自动打包会移除 `Avalonia*`、`SkiaSharp*`、`HarfBuzzSharp*`、`MicroCom*` 及相关 runtime/native 资产。

公共渲染 API 使用 `ShiroBot.AvaloniaSdk` 命名空间，类型由 `ShiroBot.SDK.dll` 提供。插件项目只需引用一个 `ShiroBot.SDK` 包。

## Rider AXAML 预览

模板在 **Debug** 配置默认启用预览支持。先还原 NuGet 并 Debug 构建一次，
再打开项目中的 `.axaml` 文件，在预览器项目选择框选插件项目。
预览和插件 Run / Debug 是不同入口：卡片预览使用 SDK 生成的设计入口，
运行配置仍直接启动 ShiroBot 宿主。

项目使用当前 SDK，并在 Debug 配置中启用预览：

```xml
<PropertyGroup Condition="'$(Configuration)' == 'Debug'">
  <ShiroBotAvaloniaPreviewerSupport>true</ShiroBotAvaloniaPreviewerSupport>
  <ShiroBotPluginPackagingEnabled>false</ShiroBotPluginPackagingEnabled>
</PropertyGroup>
```

SDK 会生成 `BuildAvaloniaApp` 设计入口和 `.runtimeconfig.json`；Debug 输出保留
预览依赖与 PDB。Release 仍按插件分发规则打包，不需要把预览依赖部署到宿主。
如项目已有 Avalonia 启动入口，保留自己的 `StartupObject`，并提供 `BuildAvaloniaApp`。

出现 **No project** 时，先确认已引用当前 SDK 并启用预览支持，
再检查 IDE 当前使用 Debug 配置并已重新加载、还原和构建项目。
通过链接引入的 AXAML 也必须出现在插件项目的 `AvaloniaXaml` 项中，
预览器选择的是包含该文件的插件项目，而非依赖库或宿主。
预览数据可在 AXAML 中用 `Design.DataContext` 设置，避免在设计模式访问网络或宿主上下文。

## 创建控件

`src/Views/HelloCard.axaml`：

```xml
<UserControl
    xmlns="https://github.com/avaloniaui"
    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
    x:Class="HelloPlugin.Views.HelloCard"
    Width="720"
    Background="#17151F">
  <Border Padding="32">
    <StackPanel Spacing="12">
      <TextBlock Text="{Binding Title}"
                 FontSize="32"
                 Foreground="White" />
      <TextBlock Text="{Binding Description}"
                 FontSize="18"
                 Foreground="#D0C8DD"
                 TextWrapping="Wrap" />
    </StackPanel>
  </Border>
</UserControl>
```

`src/Views/HelloCard.axaml.cs`：

```csharp
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace HelloPlugin.Views;

public partial class HelloCard : UserControl
{
    public HelloCard()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
```

## 渲染并发送

固定布局可以使用上面的编译期 AXAML 控件。需要独立发布或热更新布局时，也可以把 AXAML 作为普通文本交给宿主，在运行时编译：

```csharp
const string card = """
    <TextBlock xmlns="https://github.com/avaloniaui"
               Width="360" Height="64" FontSize="22" Text="{Binding}"/>
    """;
var png = await Context.Render!.RenderPngAsync(card, "今日排行榜");
```

`RenderPngAsync`、`RenderPngFromFileAsync` 和 `RenderPngToFileUriAsync` 共享宿主进程内的模板缓存。**保持 AXAML 文本不变，通过 `DataContext` 传入不同的数据**。每次渲染创建独立控件树和名称作用域。文件入口每次读取文件，内容改变后使用新模板，连空格变化也会影响缓存命中。

宿主按最近使用顺序保留最多 32 个模板。超过 32,768 个 UTF-16 代码单元、包含 `x:Class` 或自定义 CLR 命名空间的模板走原始加载路径。插件卸载或宿主关闭时清空缓存。缓存不会跨版本保存生成的代码；升级后仍需保证模板使用的 Avalonia 控件、属性和资源可用。

当适配器与宿主共享文件系统、支持 `file://` 且在 `ReplyAsync` 完成前已读完文件时，可以直接发送临时文件 URI，避免创建 PNG 字节数组和 Base64 字符串：

```csharp
using HelloPlugin.Views;
using ShiroBot.AvaloniaSdk;
using ShiroBot.SDK.Models;

private async Task HandleCardAsync(MessageEvent message)
{
    if (Context.Render is null)
    {
        await Context.Message.ReplyAsync(
            message,
            "宿主 Avalonia 渲染初始化失败。");
        return;
    }

    var viewModel = new
    {
        Title = "ShiroBot",
        Description = "由 Avalonia Headless 渲染的插件卡片"
    };

    var uri = await Context.RenderControlPngToFileUriAsync<HelloCard>(viewModel);
    try
    {
        await Context.Message.ReplyAsync(message, new ImageSegment(uri));
    }
    finally
    {
        File.Delete(new Uri(uri).LocalPath);
    }
}
```

远端适配器或延迟读取文件的适配器需要按其协议选择传输方式。例如，支持 `base64://` 时可以使用：

```csharp
var png = await Context.RenderControlPngAsync<HelloCard>(viewModel);
await Context.Message.ReplyAsync(message, new ImageSegment("base64://" + Convert.ToBase64String(png)));
```

`RenderControlPngAsync<TView>` 会在 Avalonia UI 线程创建控件并设置 `DataContext`。不要在插件工作线程直接创建或操作 Avalonia 控件。

宿主在后台编码 PNG。同尺寸、同 DPI 的位图可以复用。空闲约 750 毫秒后最多保留最近使用的一张位图（不超过 12 MiB），约 4 秒后释放全部空闲位图。进程常驻内存不一定同步下降。

使用中与缓存的原始像素共享预算，默认取运行时可用内存的 1/16，限制在 12～24 MiB。可在宿主启动前设置环境变量 `SHIROBOT_RENDER_BUDGET_MIB` 调整上限（整数 12～36，非法值使用默认值）。例如 1440 × 1920 位图约占 10.55 MiB，预算为 12、24、36 MiB 时分别最多同时处理 1、2、3 张，实际并发还受可用处理器数量限制。单张超出预算时独占渲染且不缓存。预算不包括编码结果、控件和字体等内存。

PNG 压缩策略可能随版本或平台变化，请按解码后的像素校验画面。

## 主题与尺寸

宿主核心配置控制默认主题：

```toml
avalonia_theme = "Dark"
```

支持 `Light`、`Dark` 和 `Auto`。插件也可以通过渲染选项指定尺寸、DPI 或主题；没有显式指定时应保证控件本身具有可测量的宽高或内容约束。

## 卸载与热更新

Avalonia 由宿主统一加载，它在进程级的属性注册表里按控件类型缓存属性和元数据。插件卸载时，宿主会从这些缓存中移除插件程序集里的类型和插件自己注册的属性，渲染过的控件（包括带 `StyledProperty` 的自定义控件）不会妨碍插件程序集回收。

不要把插件的控件、样式或资源加入 `Application.Current` 的全局 `Styles` 或 `Resources`，也不要自行注册字体集合等全局状态；宿主不会清理这些修改。

## 常见问题

### `Context.Render` 是 `null`

Avalonia 初始化失败。插件必须提供降级提示，不能假设渲染服务一定可用。

### 出现类型无法转换

检查插件输出中是否携带了自己的 Avalonia、SkiaSharp 或 HarfBuzzSharp DLL。宿主和插件各加载一份会导致类型身份不同。部署时只复制插件主 DLL。

### AXAML 没有编译

确保项目引用 `ShiroBot.SDK`，并且文件 Build Action 是 `AvaloniaResource`。可以在项目中显式添加：

```xml
<ItemGroup>
  <AvaloniaResource Include="Assets\**" />
</ItemGroup>
```
