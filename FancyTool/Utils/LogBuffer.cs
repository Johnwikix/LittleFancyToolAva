using Avalonia.Collections;
using Avalonia.Threading;
using System.Buffers;
using System.ComponentModel;
using FancyToolAva.Models;

namespace FancyToolAva.Utils
{
    /// <summary>终端滚动日志。接收线程只写有界队列，绑定列表及其通知始终在 UI 线程更新。</summary>
    public sealed class LogBuffer : INotifyPropertyChanged, IDisposable
    {
        private static readonly PropertyChangedEventArgs CountChanged = new(nameof(Count));
        private static readonly PropertyChangedEventArgs EvictedChanged = new(nameof(EvictedRows));
        private readonly Lock _gate = new();
        private readonly Queue<LogEntry> _pending = new();
        private readonly DispatcherTimer? _flushTimer;
        private int _maxLines = 100_000;
        private long _pendingCharacters;
        private long _visibleCharacters;
        private long _pendingEvictions;
        private volatile bool _hasPending;
        private int _flushPosted;

        public event PropertyChangedEventHandler? PropertyChanged;
        public event Action<LogKind, string>? EntryEnqueued;

        public AvaloniaList<LogEntry> Entries { get; } = new();
        public int Count => Entries.Count;
        public long EvictedRows { get; private set; }

        // 只有行数限制时，连续大报文的 HEX 日志会占用数 GB。每个队列按行数和字符数双重裁剪，
        // 保留完整末行，单次发送一行超过预算时不截断用户数据。
        private long CharacterBudget => Math.Min((long)_maxLines * 512, 8 * 1024 * 1024);

        public int MaxLines
        {
            get => _maxLines;
            set
            {
                int limit = Math.Max(1, value);
                lock (_gate)
                {
                    if (_maxLines == limit) return;
                    _maxLines = limit;
                    TrimPending();
                    if (_pending.EnsureCapacity(0) > 2L * limit) _pending.TrimExcess();
                }
                if (Dispatcher.UIThread.CheckAccess()) TrimVisible();
                else Dispatcher.UIThread.Post(TrimVisible);
            }
        }

        public LogBuffer() : this(16) { }

        public LogBuffer(int flushIntervalMs) : this(flushIntervalMs, true) { }

        public LogBuffer(bool autoFlush) : this(16, autoFlush) { }

        public LogBuffer(int flushIntervalMs, bool autoFlush)
        {
            if (!autoFlush) return;
            _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(flushIntervalMs) };
            _flushTimer.Tick += OnFlushTimer;
            _flushTimer.Start();
        }

        public void Enqueue(LogKind kind, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var entry = new LogEntry(kind, text);
            lock (_gate)
            {
                _pending.Enqueue(entry);
                _pendingCharacters += text.Length;
                TrimPending();
                _hasPending = true;
            }
            EntryEnqueued?.Invoke(kind, text);
        }

        private void TrimPending()
        {
            while (_pending.Count > _maxLines || (_pending.Count > 1 && _pendingCharacters > CharacterBudget))
            {
                _pendingCharacters -= _pending.Dequeue().Text.Length;
                _pendingEvictions++;
            }
        }

        public void EnqueueLine(LogKind kind, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            int start = 0;
            while (start < text.Length)
            {
                int newline = text.IndexOf('\n', start);
                if (newline < 0)
                {
                    Enqueue(kind, text[start..]);
                    return;
                }
                int end = newline > start && text[newline - 1] == '\r' ? newline - 1 : newline;
                if (end > start) Enqueue(kind, text[start..end]);
                start = newline + 1;
            }
        }

        public void Append(LogKind kind, string text) => Enqueue(kind, text);
        public void AppendLine(LogKind kind, string text) => EnqueueLine(kind, text);

        public void Clear()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(Clear);
                return;
            }
            lock (_gate)
            {
                _pending.Clear();
                _pendingCharacters = 0;
                _pendingEvictions = 0;
                _hasPending = false;
            }
            _visibleCharacters = 0;
            EvictedRows = 0;
            PropertyChanged?.Invoke(this, EvictedChanged);
            Entries.Clear();
            PropertyChanged?.Invoke(this, CountChanged);
        }

        private void OnFlushTimer(object? sender, EventArgs args) => FlushBatch();

        // 一次节拍只给 UI 有限的新增行。显式 Flush 用于保存前取得完整快照。
        internal void FlushBatch(int limit = 512) => Flush(limit);

        public void Flush() => Flush(int.MaxValue);

        private void Flush(int limit)
        {
            if (!_hasPending) return;
            if (!Dispatcher.UIThread.CheckAccess())
            {
                if (Interlocked.Exchange(ref _flushPosted, 1) == 0)
                    Dispatcher.UIThread.Post(() =>
                    {
                        Interlocked.Exchange(ref _flushPosted, 0);
                        Flush(limit);
                    });
                return;
            }

            LogEntry[] batch;
            int count;
            long characters = 0;
            long evicted;
            lock (_gate)
            {
                count = Math.Min(limit, _pending.Count);
                if (count == 0) return;
                batch = ArrayPool<LogEntry>.Shared.Rent(count);
                for (int i = 0; i < count; i++)
                {
                    var entry = _pending.Dequeue();
                    batch[i] = entry;
                    characters += entry.Text.Length;
                }
                _pendingCharacters -= characters;
                evicted = _pendingEvictions;
                _pendingEvictions = 0;
                _hasPending = _pending.Count > 0;
            }
            int previousCount = Count;
            try
            {
                evicted += RemoveOldest(count, characters);
                _visibleCharacters += characters;
                Entries.AddRange(new ArraySegment<LogEntry>(batch, 0, count));
            }
            finally
            {
                ArrayPool<LogEntry>.Shared.Return(batch, clearArray: true);
            }
            if (Count != previousCount) PropertyChanged?.Invoke(this, CountChanged);
            RecordEvictions(evicted);
        }

        private void RecordEvictions(long removed)
        {
            if (removed == 0) return;
            EvictedRows += removed;
            PropertyChanged?.Invoke(this, EvictedChanged);
        }

        private void TrimVisible()
        {
            int previousCount = Count;
            RecordEvictions(RemoveOldest(0, 0));
            // 大量会话依次切到前台后，不能让每一路永久保留 2 万行的引用数组。
            if (Entries.Capacity > 2L * _maxLines) Entries.Capacity = Math.Max(_maxLines, Count);
            if (Count != previousCount) PropertyChanged?.Invoke(this, CountChanged);
        }

        private int RemoveOldest(int incomingCount, long incomingCharacters)
        {
            int remove = 0;
            int total = Entries.Count + incomingCount;
            while (remove < Entries.Count && (total - remove > _maxLines ||
                (total - remove > 1 && _visibleCharacters + incomingCharacters > CharacterBudget)))
            {
                _visibleCharacters -= Entries[remove++].Text.Length;
            }
            if (remove > 0) Entries.RemoveRange(0, remove);
            return remove;
        }

        public void Dispose()
        {
            if (_flushTimer is null) return;
            _flushTimer.Stop();
            _flushTimer.Tick -= OnFlushTimer;
        }
    }
}
