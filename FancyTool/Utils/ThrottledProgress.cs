using Avalonia.Threading;

namespace FancyToolAva.Utils;

/// <summary>每个任务最多保留一个 UI 回调，下一次采样由新的报告触发，空闲时没有计时器。</summary>
public sealed class ThrottledProgress<T>(Action<T> action, TimeSpan interval) : IProgress<T>, IDisposable
{
    private readonly long _intervalMs = (long)interval.TotalMilliseconds;
    private readonly object _gate = new();
    private T _latest = default!;
    private long _nextTick;
    private bool _posted;
    private bool _disposed;

    public void Report(T value)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _latest = value;
            long now = Environment.TickCount64;
            if (_posted || now < _nextTick) return;
            _nextTick = now + _intervalMs;
            _posted = true;
        }
        Dispatcher.UIThread.Post(Publish, DispatcherPriority.Background);
    }

    private void Publish()
    {
        T value;
        lock (_gate)
        {
            if (_disposed) return;
            _posted = false;
            value = _latest;
        }
        action(value);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _latest = default!;
        }
    }
}
