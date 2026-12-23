using System.Runtime.CompilerServices;
using ShiroBot.SDK.Models;

namespace ShiroBot.SDK.Plugin;

/// <summary>
///     Marks an event as handled so plugins with a larger <see cref="ShiroBot.SDK.Core.BotPluginAttribute.Priority" />
///     skip it; plugins with the same priority still receive it. <see cref="PluginBase" /> marks a message itself when
///     an explicit command route (<c>MapExact</c> / <c>MapPrefix</c>) matches, and the host also marks it when a plugin
///     sends a reply during dispatch.
/// </summary>
// Preserve published extension-method metadata; extension blocks add generated public types.
// ReSharper disable ConvertToExtensionBlock
public static class BotEventHandling
{
    // Keyed by instance: events are records, so the mark must not take part in equality or `with` copies.
    private static readonly ConditionalWeakTable<BotEvent, object> Handled = new();
    private static readonly ConditionalWeakTable<BotEvent, SharedMark> Shared = new();
    private static readonly ConditionalWeakTable<BotEvent, string> HandledBy = new();
    private static readonly AsyncLocal<string?> CurrentHandler = new();

    internal static IDisposable EnterHandlerScope(string pluginName)
    {
        var previous = CurrentHandler.Value;
        CurrentHandler.Value = pluginName;
        return new HandlerScope(previous);
    }

    // A host-created prefix-stripped view represents the same incoming event. Ordinary
    // record `with` copies still have independent handling state, as before.
    internal static void ShareHandlingState(BotEvent source, BotEvent view)
    {
        // Share only the mark: retaining a view must not retain the original event/segments.
        var mark = Shared.GetValue(source, static _ => new SharedMark());
        if (Handled.TryGetValue(source, out _)) Volatile.Write(ref mark.Value, true);
        if (HandledBy.TryGetValue(source, out var handler)) Interlocked.CompareExchange(ref mark.HandledBy, handler, null);
        Shared.Add(view, mark);
    }

    public static void MarkHandled(this BotEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        Handled.TryAdd(e, Handled);
        var handler = CurrentHandler.Value;
        if (!string.IsNullOrWhiteSpace(handler)) HandledBy.TryAdd(e, handler);
        if (Shared.TryGetValue(e, out var mark))
        {
            Volatile.Write(ref mark.Value, true);
            if (!string.IsNullOrWhiteSpace(handler)) Interlocked.CompareExchange(ref mark.HandledBy, handler, null);
        }
    }

    public static bool IsHandled(this BotEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return Handled.TryGetValue(e, out _) ||
               (Shared.TryGetValue(e, out var mark) && Volatile.Read(ref mark.Value));
    }

    internal static string? GetHandledBy(this BotEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (HandledBy.TryGetValue(e, out var handler)) return handler;
        return Shared.TryGetValue(e, out var mark) ? Volatile.Read(ref mark.HandledBy) : null;
    }

    private sealed class SharedMark
    {
        internal bool Value;
        internal string? HandledBy;
    }

    private sealed class HandlerScope(string? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            CurrentHandler.Value = previous;
        }
    }
}