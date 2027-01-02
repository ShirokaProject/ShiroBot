using Avalonia.Controls;
using Avalonia.Threading;
using ShiroBot.Integrations.Avalonia;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Verification;

internal static class AxamlTemplateVerification
{
    private const string Card = """
        <?xml version="1.0" encoding="utf-8"?>
        <Border xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                Width="120" Height="48" Background="White">
          <Border.Resources><SolidColorBrush x:Key="Ink" Color="Red"/></Border.Resources>
          <TextBlock x:Name="Label" Text="{Binding}" Foreground="{StaticResource Ink}"/>
        </Border>
        """;

    internal static async Task RunAsync(IRenderContext renderer)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var cache = AvaloniaHostBootstrapper.Templates!;
            cache.Clear();
            var first = cache.Create(Card);
            var second = cache.Create(Card);
            if (cache.Count != 1 || ReferenceEquals(first, second)) throw new Exception("Expected one factory for two roots.");
            first.DataContext = "A";
            second.DataContext = "B";
            if (NameScope.GetNameScope(first)?.Find("Label") is not TextBlock { Text: "A" } ||
                NameScope.GetNameScope(second)?.Find("Label") is not TextBlock { Text: "B" })
                throw new Exception("Template lost its namescope or reused a binding.");
        });

        var a = await renderer.RenderPngAsync(Card, "A");
        var b = await renderer.RenderPngAsync(Card, "B");
        if (a.AsSpan().SequenceEqual(b)) throw new Exception("DataContext did not change the image.");
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            var image = await renderer.RenderPngAsync(Card, i % 2 == 0 ? "A" : "B");
            if (!image.AsSpan().SequenceEqual(i % 2 == 0 ? a : b)) throw new Exception("Concurrent AXAML data leaked.");
        }));

        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, Card);
            var original = await renderer.RenderPngFromFileAsync(path, "A");
            await File.WriteAllTextAsync(path, Card.Replace("Red", "Tan", StringComparison.Ordinal));
            var edited = await renderer.RenderPngFromFileAsync(path, "A");
            if (!original.AsSpan().SequenceEqual(a) || edited.AsSpan().SequenceEqual(original))
                throw new Exception("Edited AXAML file used a stale factory.");
        }
        finally { File.Delete(path); }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var cache = AvaloniaHostBootstrapper.Templates!;
            if (cache.Count != 2) throw new Exception("File and string templates did not share the cache.");
            var edited = Card.Replace("Red", "Tan", StringComparison.Ordinal);
            for (var i = 2; i < AxamlTemplateCache.Capacity; i++) cache.Create($"{Card}<!--{i}-->");
            cache.Create(Card);
            cache.Create($"{Card}<!--new-->");
            if (cache.Count != AxamlTemplateCache.Capacity || !cache.Contains(Card) || cache.Contains(edited))
                throw new Exception("LRU eviction failed to protect the most recently used template.");
            cache.Clear();
            if (cache.Count != 0) throw new Exception("Template cache did not clear.");
            var custom = Card.Replace("<Border xmlns=", "<Border xmlns:local=\"using:MyPlugin\" xmlns=", StringComparison.Ordinal);
            if (cache.Create(custom) is not Border || cache.Create(Card + new string(' ', 32768)) is not Border || cache.Count != 0)
                throw new Exception("Custom namespaces and large sources should use the original loader.");
        });
        Console.WriteLine("PASS AXAML template factory isolation, bindings, namescopes, resources, and live edits.");
    }
}
