using Avalonia;
using Avalonia.Media.Imaging;

namespace ShiroBot.Integrations.Avalonia;

/// <summary>Only detached CPU bitmaps are cached. Active frames and idle frames share one budget.</summary>
internal sealed class RenderFramePool : IDisposable
{
    // Keep large server defaults off memory-constrained hosts. One oversized frame may
    // still run exclusively; retaining it after the request would defeat the budget.
    internal static readonly int BudgetMiB = (int)Math.Clamp(
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (16L * 1024 * 1024), 12, 36);
    internal static readonly int Capacity = Math.Clamp(Environment.ProcessorCount, 1, 3);
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);
    private readonly Lock _lock = new();
    private readonly List<(RenderTargetBitmap Frame, int Charge, long Since)> _idle = new(Capacity);
    private readonly TimeProvider _clock;
    private readonly Func<bool> _underPressure;
    private readonly ITimer _timer;
    private int _allocated;
    private bool _disposed;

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

            if (_idle.Count == 0) _timer.Change(Lifetime, Timeout.InfiniteTimeSpan);
            _idle.Add((frame, charge, _clock.GetTimestamp()));
        }
    }

    private static bool UnderPressure()
    {
        var info = GC.GetGCMemoryInfo();
        return info.HighMemoryLoadThresholdBytes > 0 && info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes;
    }

    internal void Trim()
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (_underPressure()) Clear();
            while (_idle.Count > 0)
            {
                var remaining = Lifetime - _clock.GetElapsedTime(_idle[0].Since);
                if (remaining > TimeSpan.Zero)
                {
                    _timer.Change(remaining, Timeout.InfiniteTimeSpan);
                    return;
                }
                EvictOldest();
            }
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
