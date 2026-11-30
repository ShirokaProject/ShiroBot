using Avalonia;
using Avalonia.Controls;
using ShiroBot.AvaloniaSdk;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.AvaloniaUnloadProbe;

/// <summary>
///     A plugin control with its own styled property, the shape Avalonia's process-wide property caches keep alive
///     after one render unless the host removes the plugin's types from them on unload.
/// </summary>
public sealed class ProbeCard : StackPanel
{
    public static readonly StyledProperty<double> TextSizeProperty =
        AvaloniaProperty.Register<ProbeCard, double>(nameof(TextSize), 12);

    public ProbeCard()
    {
        Width = 160;
        Children.Add(new TextBlock { Text = "unload probe", FontSize = TextSize });
    }

    public double TextSize
    {
        get => GetValue(TextSizeProperty);
        set => SetValue(TextSizeProperty, value);
    }
}

[BotPlugin("avalonia-unload-probe", Name = "Avalonia unload probe", Version = "1.0.0")]
public sealed class AvaloniaUnloadProbePlugin : PluginBase
{
    protected override async Task LoadAsync()
    {
        var png = await Context.RenderControlPngAsync<ProbeCard>();
        if (png.Length == 0) throw new InvalidOperationException("The probe card rendered nothing.");
    }
}
