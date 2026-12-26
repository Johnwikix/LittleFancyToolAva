using System.Buffers;

namespace FancyToolAva.Services;

/// <summary>
/// 每条字节流独立分帧。空闲后发布短帧，持续不断流时按 64 KiB 分块，
/// 避免长时间没有日志且无限累计字节。定时器与读取线程按同一顺序交付。
/// </summary>
internal sealed class TerminalFrameBuffer(Action<byte[]> publish, Action<Exception> onTimerError) : IDisposable
{
    internal const int MaxFrameBytes = 64 * 1024;

    private readonly Lock _gate = new();
    private ArrayBufferWriter<byte>? _buffer;
    private Timer? _timer;
    private long _deadline;
    private bool _closed;

    public void Append(ReadOnlySpan<byte> bytes, int idleMs)
    {
        if (bytes.IsEmpty) return;
        lock (_gate)
        {
            if (_closed) return;
            if (idleMs <= 0)
            {
                FlushCore();
                if (!_closed) publish(bytes.ToArray());
                return;
            }

            _buffer ??= new ArrayBufferWriter<byte>(4096);
            while (!bytes.IsEmpty && !_closed)
            {
                int length = Math.Min(MaxFrameBytes - _buffer.WrittenCount, bytes.Length);
                _buffer.Write(bytes[..length]);
                bytes = bytes[length..];
                if (_buffer.WrittenCount == MaxFrameBytes) FlushCore();
            }
            if (_closed || _buffer.WrittenCount == 0) return;
            _deadline = Environment.TickCount64 + idleMs;
            _timer ??= new Timer(OnIdle, null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(idleMs, Timeout.Infinite);
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (_closed) return;
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            FlushCore();
        }
    }

    private void OnIdle(object? state)
    {
        try
        {
            lock (_gate)
            {
                if (_closed || _buffer is not { WrittenCount: > 0 }) return;
                // Change 无法撤回已入队的回调。按最新的空闲截止时刻复核。
                long remaining = _deadline - Environment.TickCount64;
                if (remaining > 0)
                {
                    _timer?.Change((int)Math.Min(remaining, int.MaxValue), Timeout.Infinite);
                    return;
                }
                FlushCore();
            }
        }
        catch (Exception ex)
        {
            onTimerError(ex);
        }
    }

    private void FlushCore()
    {
        if (_buffer is not { WrittenCount: > 0 }) return;
        byte[] bytes = _buffer.WrittenSpan.ToArray();
        _buffer.ResetWrittenCount();
        publish(bytes);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
