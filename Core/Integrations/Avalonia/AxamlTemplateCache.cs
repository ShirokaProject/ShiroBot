using System.Xml;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Threading;

namespace ShiroBot.Integrations.Avalonia;

/// <summary>UI-thread-only cache of deferred AXAML factories. Never retain controls or request data.</summary>
internal sealed class AxamlTemplateCache
{
    internal const int Capacity = 32;
    private const int MaxLength = 32 * 1024;
    private const string AvaloniaXml = "https://github.com/avaloniaui";
    private const string XamlXml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private readonly Dictionary<string, LinkedListNode<Entry>> _index = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _recent = new();
    private sealed record Entry(string Source, Template Factory);

    internal int Count => _index.Count;
    internal bool Contains(string source) => _index.ContainsKey(source);

    internal void Clear()
    {
        Dispatcher.UIThread.VerifyAccess();
        _index.Clear();
        _recent.Clear();
    }

    internal Control Create(string source)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (source.Length > MaxLength) return LoadDirect(source);
        if (_index.TryGetValue(source, out var node))
        {
            _recent.Remove(node);
            _recent.AddFirst(node);
            return Build(node.Value.Factory);
        }

        Template? template;
        Control? control;
        try
        {
            template = Compile(source);
            control = template is null ? null : Build(template);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            // Preserve the original loader's diagnostics and support markup valid only at the root.
            return LoadDirect(source);
        }

        if (template is null || control is null) return LoadDirect(source);
        if (_index.Count == Capacity)
        {
            _index.Remove(_recent.Last!.Value.Source);
            _recent.RemoveLast();
        }
        _index.Add(source, _recent.AddFirst(new Entry(source, template)));
        return control;
    }

    internal static Control LoadDirect(string source) =>
        AvaloniaRuntimeXamlLoader.Load(source) as Control
        ?? throw new InvalidOperationException("AXAML 顶层节点必须是 Control。");

    private static Template? Compile(string source)
    {
        using var reader = XmlReader.Create(new StringReader(source), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null
        });
        var root = XElement.Load(reader, LoadOptions.PreserveWhitespace);
        if (root.Name.NamespaceName != AvaloniaXml || root.Attribute(XName.Get("Class", XamlXml)) is not null)
            return null;

        // XamlX requires xmlns declarations on the outermost element. Don't cache CLR namespaces:
        // their types can belong to a collectible plugin, or change after a plugin update.
        var wrapper = new XElement(XName.Get("Template", AvaloniaXml));
        foreach (var attr in root.Attributes().Where(a => a.IsNamespaceDeclaration))
        {
            if (attr.Value is not (AvaloniaXml or XamlXml or "http://schemas.microsoft.com/expression/blend/2008"
                or "http://schemas.openxmlformats.org/markup-compatibility/2006")) return null;
            wrapper.Add(attr);
        }
        wrapper.Add(root);
        var markup = wrapper.ToString(SaveOptions.DisableFormatting | SaveOptions.OmitDuplicateNamespaces);
        return AvaloniaRuntimeXamlLoader.Load(markup) as Template;
    }

    private static Control Build(Template template)
    {
        // Template.Build() discards the namescope, which standalone AXAML exposes on its root.
        var result = TemplateContent.Load(template.Content)
                     ?? throw new InvalidOperationException("AXAML 模板没有生成控件。");
        NameScope.SetNameScope(result.Result, result.NameScope);
        return result.Result;
    }
}
