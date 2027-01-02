using Avalonia;
using Avalonia.Media.Imaging;

namespace ShiroBot.Integrations.Avalonia;

/// <summary>Only detached CPU bitmaps are cached. Active frames and idle frames share one budget.</summary>
internal sealed class RenderFramePool : IDisposable
{
    // One oversized frame may still run exclusively; never cache it after the request.
    internal static readonly int BudgetMiB = (int)Math.Clamp(
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (16L * 1024 * 1024), 12, BudgetLimit());
    internal static readonly int Capacity = Math.Clamp(Environment.ProcessorCount, 1, 3);
    private static readonly TimeSpan BurstLifetime = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(4);
    private const int WarmFrameBytes = 12 * 1024 * 1024;
    private readonly Lock _lock = new();
    private readonly List<(RenderTargetBitmap Frame, int Charge, long Since)> _idle = new(Capacity);
    private readonly TimeProvider _clock;
    private readonly Func<bool> _underPressure;
    private readonly ITimer _timer;
    private int _allocated;
    private bool _disposed;

    private static int BudgetLimit()
    {
        return int.TryParse(Environment.GetEnvironmentVariable("SHIROBOT_RENDER_BUDGET_MIB"), out var value)
               && value is >= 12 and <= 36 ? value : 24;
    }

    internal RenderFramePool(TimeProvider? clock = null, Func<bool>? underPressure = null)
    {
        _clock = clock ?? TimeProvider.System;
        _underPressure = underPressure ?? UnderPressure;
        // First render can originate from a collectible plugin. Don't retain its execution context.
        using var flow = ExecutionContext.SuppressFlow();
        _timer = _clock.CreateTimer(static state => ((RenderFramePool)state!).Trim(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal static int Charge(PixelSize size)
    {
        var mib = Math.Ceiling((double)size.Width * size.Height * 4 / (1024 * 1024));
        return (int)Math.Clamp(mib, BudgetMiB / Capacity, BudgetMiB);
    }

    // The caller already holds the matching concurrency permits. Eviction can always make room.
    internal RenderTargetBitmap Rent(PixelSize size, Vector dpi)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            for (var i = _idle.Count - 1; i >= 0; i--)
            {
                var frame = _idle[i].Frame;
                if (frame.PixelSize != size || frame.Dpi != dpi) continue;
                _idle.RemoveAt(i);
                return frame;
            }

            var charge = Charge(size);
            while (_allocated + charge > BudgetMiB) EvictOldest();
            var created = new RenderTargetBitmap(size, dpi);
            _allocated += charge;
            return created;
        }
    }

    internal void Return(RenderTargetBitmap frame, bool reusable)
    {
        lock (_lock)
        {
            var size = frame.PixelSize;
            var charge = Charge(size);
            var pressure = _underPressure();
            if (pressure) Clear();
            if (_disposed || !reusable || pressure || (long)size.Width * size.Height > BudgetMiB * 1024 * 1024 / 4)
            {
                _allocated -= charge;
                frame.Dispose();
                return;
            }

            _idle.Add((frame, charge, _clock.GetTimestamp()));
            // A second return shortens the first entry's lifetime. Don't postpone the
            // oldest entry's deadline when a different size is repeatedly rented.
            if (_idle.Count <= 2) ScheduleTrim();
        }
    }

    private static bool UnderPressure()
    {
        var info = GC.GetGCMemoryInfo();
        return info.HighMemoryLoadThresholdBytes > 0 && info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes;
    }

    private TimeSpan Remaining()
    {
        var entry = _idle[0];
        var size = entry.Frame.PixelSize;
        // Keep just one common-sized frame warm between closely spaced requests.
        var lifetime = _idle.Count > 1 || (long)size.Width * size.Height * 4 > WarmFrameBytes
            ? BurstLifetime : Lifetime;
        return lifetime - _clock.GetElapsedTime(entry.Since);
    }

    private void ScheduleTrim()
    {
        var delay = Remaining();
        _timer.Change(delay < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : delay,
            Timeout.InfiniteTimeSpan);
    }

    internal void Trim()
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (_underPressure()) Clear();
            while (_idle.Count > 0 && Remaining() <= TimeSpan.Zero) EvictOldest();
            if (_idle.Count > 0) ScheduleTrim();
        }
    }

    private void EvictOldest()
    {
        var entry = _idle[0];
        _idle.RemoveAt(0);
        _allocated -= entry.Charge;
        entry.Frame.Dispose();
    }

    private void Clear()
    {
        while (_idle.Count > 0) EvictOldest();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _timer.Dispose();
            Clear();
        }
    }
}
