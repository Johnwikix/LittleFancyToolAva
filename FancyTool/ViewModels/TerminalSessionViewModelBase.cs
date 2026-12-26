using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.ViewModels
{
    /// <summary>
    /// 终端类会话（串口 / TCP / UDP）中与协议无关的部分：日志、计数、未读、计时、发送选项和定时发送。
    /// 定时发送是会话级的：每一路各自一个任务和取消令牌，与页面当前显示哪一路无关。
    /// </summary>
    public abstract partial class TerminalSessionViewModelBase : ViewModelBase
    {
        private const int ActiveLogMaxLines = 20_000;
        private const int InactiveLogMaxLines = 5_000;
        // 后台会话共享每页 16,384 行（按每行 512 字符即 8 Mi 字符），避免 100 路各占用一整份。
        private const int InactivePageMaxLines = 16_384;
        private const int MaxUnreadCount = 999;

        protected readonly INotificationService _notificationService;
        private readonly TerminalOperations _operations = new();
        private readonly CancellationTokenSource _shutdownToken = new();
        private Task? _stopTask;
        private CancellationTokenSource? _pollCts;
        private CancellationTokenSource? _startup;
        private int _generation;
        private volatile bool _shutdown;
        private long? _connectedAt;
        private long _pendingRxCount;
        private long _pendingTxCount;
        private long _pendingUnread;
        private string? _pendingStatusText;
        private volatile bool _isCurrent;

        protected TerminalSessionViewModelBase(INotificationService notificationService)
        {
            _notificationService = notificationService;
            Log.MaxLines = InactiveLogMaxLines;
            Log.EntryEnqueued += (kind, text) => LogSink?.Invoke(this, kind, text);
        }

        public string Id { get; private set; } = Guid.NewGuid().ToString("N");

        /// <summary>恢复存档里的会话标识，页面靠它对上"上次选中的会话"；存档没有有效标识时保留新建的。</summary>
        protected void RestoreId(string? id)
        {
            if (!string.IsNullOrWhiteSpace(id)) Id = id;
        }

        // 兼容手工编辑或损坏的存档。重复标识保留首次出现的会话，后续会话补上独立标识。
        internal void RegisterUniqueId(HashSet<string> ids)
        {
            while (!ids.Add(Id)) Id = Guid.NewGuid().ToString("N");
        }

        /// <summary>可以收发的状态：串口为已连接，TCP 为监听中或已连接，UDP 为已启动。</summary>
        public abstract bool IsActive { get; }

        public bool IsStartingOrActive => ConnectionStatus == ConnectionStatus.Connecting || IsActive;

        public bool CanStart => !_shutdown && !IsStartingOrActive;

        internal bool HasPayload => !string.IsNullOrEmpty(SendText);

        public bool CanStartPolling => !_shutdown && IsActive && !IsPolling && HasPayload;

        protected abstract void NotifyConnectionCommands();

        /// <summary>底层取消可能晚于用户下一次启动。只允许当前请求更新会话状态。</summary>
        protected Task StartConnectionAsync(int timeoutSeconds, Func<CancellationToken, Task<bool>> start,
            Action<bool> setActive, string timeoutKey, string failureKey)
            => _operations.Track(StartConnectionCoreAsync(timeoutSeconds, start, setActive, timeoutKey, failureKey));

        private async Task StartConnectionCoreAsync(int timeoutSeconds, Func<CancellationToken, Task<bool>> start,
            Action<bool> setActive, string timeoutKey, string failureKey)
        {
            if (!CanStart) return;
            timeoutSeconds = Math.Clamp(timeoutSeconds, 1, (int)(uint.MaxValue / 1000));
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            _startup = startup;
            Interlocked.Increment(ref _generation);
            Interlocked.Exchange(ref _pendingStatusText, null);
            ConnectionStatus = ConnectionStatus.Connecting;
            try
            {
                var opening = start(startup.Token);
                bool running;
                try
                {
                    running = await opening.WaitAsync(startup.Token);
                    startup.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (startup.IsCancellationRequested)
                {
                    // 串口驱动进入 Open 后无法中断。界面按时恢复可用，仍保留真实任务供关闭时等待。
                    _ = _operations.Track(opening);
                    if (_startup == startup) RequestTransportStop();
                    throw;
                }
                if (_startup != startup) return;
                setActive(running);
                if (!running) ConnectionStatus = ConnectionStatus.Idle;
            }
            catch (Exception ex)
            {
                if (_startup != startup) return;
                setActive(false);
                bool timeout = ex is OperationCanceledException;
                ConnectionStatus = timeout ? ConnectionStatus.Idle : ConnectionStatus.Error;
                string message = timeout ? LocalizationRegistry.Get(timeoutKey, timeoutSeconds)
                    : LocalizationRegistry.Get(failureKey, ex.Message);
                Log.Append(timeout ? LogKind.Warn : LogKind.Error, message);
                RaiseFault(message);
            }
            finally
            {
                if (_startup == startup) _startup = null;
            }
        }

        protected void CancelConnection()
        {
            Interlocked.Increment(ref _generation);
            var startup = _startup;
            _startup = null;
            startup?.Cancel();
            CancelPolling();
            if (!IsActive) ConnectionStatus = ConnectionStatus.Idle;
        }

        protected void DispatchConnectionEvent(Action apply)
        {
            int generation = Volatile.Read(ref _generation);
            Dispatcher.UIThread.Post(() =>
            {
                if (!_shutdown && generation == _generation) apply();
            });
        }

        /// <summary>下拉项与合并日志行前缀使用的名称。</summary>
        public abstract string DisplayName { get; }

        /// <summary>启动定时发送但会话不活跃时的提示键。</summary>
        protected abstract string NotActiveMessageKey { get; }

        /// <summary>定时发送出错的日志键，参数为异常消息。</summary>
        protected abstract string TimedSendErrorMessageKey { get; }

        /// <summary>把收发字节解码为日志文本。</summary>
        protected abstract string DecodeBytes(byte[] bytes);

        protected virtual string DecodeReceivedBytes(byte[] bytes) => DecodeBytes(bytes);

        /// <summary>手动发送一帧。</summary>
        public Task SendManualAsync() => _shutdown ? Task.CompletedTask : _operations.Track(SendManualCoreAsync());

        protected abstract Task SendManualCoreAsync();

        protected CancellationToken ShutdownToken => _shutdownToken.Token;

        protected int ConnectionGeneration => Volatile.Read(ref _generation);

        protected void ReportSendFailure(int generation, string key, Exception error)
        {
            if (_shutdown || generation != ConnectionGeneration) return;
            string message = LocalizationRegistry.Get(key, error.Message);
            Log.Enqueue(LogKind.Error, message);
            RaiseFault(message);
        }

        protected Task SaveSessionLogAsync(IFileDialogService dialog, string prefix)
            => _shutdown ? Task.CompletedTask : _operations.Track(LogFileHelper.SaveAsync(
                Log, dialog, _notificationService, prefix, _shutdownToken.Token));

        protected abstract Task StopTransportAsync();

        protected void RequestTransportStop() => _ = _operations.Track(StopTransportAsync());

        /// <summary>
        /// 定时发送每一拍的发送动作。开始定时发送时在 UI 线程上调用一次，
        /// 发送目标（编码、所选客户端等）在这里取快照，之后修改界面不影响进行中的定时发送。
        /// </summary>
        protected abstract Func<CancellationToken, ValueTask<bool>>? CreatePollingSender();

        /// <summary>需要提示用户的错误；由页面决定是否弹窗（只有当前会话才弹）。</summary>
        public event Action<TerminalSessionViewModelBase, string>? Faulted;

        protected void RaiseFault(string message)
        {
            Faulted?.Invoke(this, message);
        }

        public Action<TerminalSessionViewModelBase, LogKind, string>? LogSink { get; set; }

        public LogBuffer Log { get; } = new(autoFlush: false);

        public string SendText
        {
            get;
            set
            {
                bool empty = string.IsNullOrEmpty(field);
                if (!SetProperty(ref field, value) || empty == string.IsNullOrEmpty(value)) return;
                OnPropertyChanged(nameof(HasPayload));
                NotifyPollingCommand();
            }
        } = string.Empty;

        public string StatusText
        {
            get;
            set => SetProperty(ref field, value);
        } = string.Empty;

        public string StatusDetail
        {
            get;
            set => SetProperty(ref field, value);
        } = string.Empty;

        public bool IsHexSend
        {
            get;
            set => SetProperty(ref field, value);
        }

        public bool IsHexDisplay
        {
            get;
            set
            {
                if (SetProperty(ref field, value) && !_shutdown) OnHexDisplayChanged(value);
            }
        }

        protected virtual void OnHexDisplayChanged(bool hex) { }

        public bool IsPolling
        {
            get;
            private set
            {
                if (SetProperty(ref field, value)) NotifyPollingCommand();
            }
        }

        private void NotifyPollingCommand()
        {
            OnPropertyChanged(nameof(CanStartPolling));
            StartPollingCommand.NotifyCanExecuteChanged();
            StopPollingCommand.NotifyCanExecuteChanged();
        }

        public int PollInterval
        {
            get;
            set => SetProperty(ref field, value);
        } = 1000;

        public ConnectionStatus ConnectionStatus
        {
            get;
            set
            {
                if (!SetProperty(ref field, value)) return;
                OnPropertyChanged(nameof(StateText));
                OnPropertyChanged(nameof(IsStartingOrActive));
                OnPropertyChanged(nameof(CanStart));
                NotifyConnectionCommands();
                NotifyPollingCommand();
            }
        } = ConnectionStatus.Idle;

        public long RxCount
        {
            get;
            set => SetProperty(ref field, value);
        }

        public long TxCount
        {
            get;
            set => SetProperty(ref field, value);
        }

        public int UnreadCount
        {
            get;
            private set
            {
                if (SetProperty(ref field, value))
                {
                    OnPropertyChanged(nameof(HasUnread));
                    OnPropertyChanged(nameof(UnreadText));
                }
            }
        }

        public bool HasUnread => UnreadCount > 0;

        public string UnreadText => UnreadCount > 99 ? "99+" : UnreadCount.ToString();

        public string ElapsedText
        {
            get;
            set => SetProperty(ref field, value);
        } = "00:00:00";

        public bool EnableSendCount
        {
            get;
            set => SetProperty(ref field, value);
        }

        public int SendCount
        {
            get;
            set => SetProperty(ref field, value);
        } = 1;

        public string StateText => ConnectionStatus switch
        {
            ConnectionStatus.Connected => LocalizationRegistry.Get("Common.Status_Connected"),
            ConnectionStatus.Connecting => LocalizationRegistry.Get("Common.Status_Connecting"),
            ConnectionStatus.Error => LocalizationRegistry.Get("Common.Status_Error"),
            _ => LocalizationRegistry.Get("Common.Status_Idle")
        };

        /// <summary>切为当前会话时清空未读，连同接收线程已记下、尚未发布的部分。</summary>
        public void MarkRead()
        {
            Interlocked.Exchange(ref _pendingUnread, 0);
            UnreadCount = 0;
        }

        /// <summary>当前会话放大日志上限，非当前会话降级，控制多路内存占用。</summary>
        public void SetActive(bool active, int inactiveCount = 1)
        {
            _isCurrent = active;
            Log.MaxLines = active ? ActiveLogMaxLines
                : Math.Clamp(InactivePageMaxLines / Math.Max(1, inactiveCount), 1, InactiveLogMaxLines);
        }

        /// <summary>语言切换后重发依赖文案的通知。</summary>
        public virtual void RefreshCulture()
        {
            // 服务回调携带已格式化的临时文案。切换语言后先显示当前连接状态，保留原始历史日志。
            Interlocked.Exchange(ref _pendingStatusText, null);
            OnPropertyChanged(nameof(StateText));
            StatusText = StateText;
        }

        /// <summary>由页面节拍在 UI 线程上调用：把累计的收发计数、未读和最新一条状态文案一次性发布。</summary>
        internal void FlushCounters()
        {
            long tx = Interlocked.Exchange(ref _pendingTxCount, 0);
            long rx = Interlocked.Exchange(ref _pendingRxCount, 0);
            if (tx > 0) TxCount += tx;
            if (rx > 0) RxCount += rx;

            long pendingUnread = Interlocked.Exchange(ref _pendingUnread, 0);
            // 切到本会话的瞬间，接收线程可能仍按"非当前"记了一笔；当前会话的未读没有意义，直接丢弃。
            if (pendingUnread > 0 && !_isCurrent)
            {
                UnreadCount = (int)Math.Min(UnreadCount + pendingUnread, MaxUnreadCount);
            }

            string? status = Interlocked.Exchange(ref _pendingStatusText, null);
            if (status is not null) StatusText = status;
        }

        internal void FlushLog(int inactiveBatch = 512) => Log.FlushBatch(_isCurrent ? 512 : inactiveBatch);

        internal void UpdateElapsed()
        {
            if (_connectedAt is { } start)
            {
                ElapsedText = LinkTestPresenter.FormatClock(Stopwatch.GetElapsedTime(start));
            }
        }

        protected void StartElapsed()
        {
            _connectedAt = Stopwatch.GetTimestamp();
            ElapsedText = "00:00:00";
        }

        protected void StopElapsed()
        {
            _connectedAt = null;
            ElapsedText = "00:00:00";
        }

        /// <summary>收到一帧：计数、按 HEX 或文本写日志；非当前会话的未读先记账，由页面节拍在 UI 线程发布。</summary>
        protected void OnReceived(byte[] bytes, bool hasTextCallback = false)
        {
            if (_shutdown) return;
            Interlocked.Increment(ref _pendingRxCount);
            if (!hasTextCallback || IsHexDisplay) AppendFrame(LogKind.Rx, bytes);

            if (!_isCurrent) Interlocked.Increment(ref _pendingUnread);
        }

        /// <summary>发出一帧：计数并按 HEX 或文本写日志。</summary>
        protected void OnSent(byte[] bytes)
        {
            if (_shutdown) return;
            Interlocked.Increment(ref _pendingTxCount);
            AppendFrame(LogKind.Tx, bytes);
        }

        private void AppendFrame(LogKind kind, byte[] bytes)
        {
            if (IsHexDisplay)
            {
                Log.Enqueue(kind, ToolMethod.ByteArrayToSpacedHexString(bytes));
            }
            else
            {
                Log.EnqueueLine(kind, kind == LogKind.Rx ? DecodeReceivedBytes(bytes) : DecodeBytes(bytes));
            }
        }

        /// <summary>
        /// 服务线程上产生的状态文案只保留最新一条，由页面节拍在 UI 线程发布：
        /// 开启帧间隔时服务层每帧触发一次，多路高速流下逐条投递会放大 UI 队列。
        /// </summary>
        protected void PostStatusText(string status)
        {
            Interlocked.Exchange(ref _pendingStatusText, status);
        }

        protected void CancelPolling()
        {
            // UI 停止与工作线程自然结束只有拿到所有权的一方负责释放。
            var cts = Interlocked.Exchange(ref _pollCts, null);
            cts?.Cancel();
            cts?.Dispose();
            IsPolling = false;
        }

        [RelayCommand]
        private void Clear()
        {
            Log.Clear();
            Interlocked.Exchange(ref _pendingRxCount, 0);
            Interlocked.Exchange(ref _pendingTxCount, 0);
            RxCount = 0;
            TxCount = 0;
        }

        [RelayCommand(CanExecute = nameof(CanStartPolling))]
        private void StartPolling()
        {
            if (_shutdown || IsPolling) return;
            if (!IsActive)
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get(NotActiveMessageKey));
                return;
            }
            if (string.IsNullOrEmpty(SendText))
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get("Session.Msg_EmptySend"));
                return;
            }
            if (IsHexSend && (!ToolMethod.TryHexStringToBytes(SendText, out var bytes) || bytes.Length == 0))
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get("Serial.Status_HexInvalid"));
                return;
            }
            var send = CreatePollingSender();
            if (send is null) return;
            int interval = Math.Max(1, PollInterval);
            int limit = EnableSendCount ? Math.Max(1, SendCount) : 0;
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            _pollCts = cts;
            IsPolling = true;
            _ = _operations.Track(Task.Run(() => PollAsync(send, interval, limit, cts, token)));
        }

        [RelayCommand(CanExecute = nameof(IsPolling))]
        private void StopPolling() => CancelPolling();

        private async Task PollAsync(Func<CancellationToken, ValueTask<bool>> send, int intervalMs, int limit,
            CancellationTokenSource cts, CancellationToken token)
        {
            int sentCount = 0;
            long intervalTicks = (long)(intervalMs * (Stopwatch.Frequency / 1000.0));
            long nextDue = Stopwatch.GetTimestamp();
            try
            {
                while (!token.IsCancellationRequested)
                {
                    bool sent = await send(token).ConfigureAwait(false);
                    if (sent && limit > 0 && ++sentCount >= limit) break;

                    // 首次立即发送。落后时跳过错过的节拍，避免卡顿后成批补发。
                    nextDue += intervalTicks;
                    long now = Stopwatch.GetTimestamp();
                    if (nextDue <= now) nextDue = now + intervalTicks;
                    double waitMs = (nextDue - now) * 1000.0 / Stopwatch.Frequency;
                    await Task.Delay((int)Math.Clamp(Math.Ceiling(waitMs), 1, int.MaxValue), token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    Log.Enqueue(LogKind.Error, LocalizationRegistry.Get(TimedSendErrorMessageKey, ex.Message));
            }
            finally
            {
                if (Interlocked.CompareExchange(ref _pollCts, null, cts) == cts)
                {
                    cts.Dispose();
                    try
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!_shutdown && _pollCts is null) IsPolling = false;
                        });
                    }
                    catch (InvalidOperationException) when (_shutdown) { }
                }
            }
        }

        /// <summary>关闭前停止启动和定时发送。服务句柄由所属 Hub 释放。</summary>
        public virtual void Shutdown()
        {
            if (_shutdown) return;
            _shutdown = true;
            _shutdownToken.Cancel();
            OnPropertyChanged(nameof(CanStart));
            NotifyConnectionCommands();
            NotifyPollingCommand();
            LogSink = null;
            CancelConnection();
            Log.Dispose();
        }

        internal Task StopAsync() => _stopTask ??= StopCoreAsync();

        private async Task StopCoreAsync()
        {
            Shutdown();
            try
            {
                // 先关闭底层句柄，以解除挂起的读写，再等待命令、轮询与日志保存。
                await StopTransportAsync();
            }
            finally
            {
                await _operations.DrainAsync();
                _shutdownToken.Dispose();
            }
        }
    }
}
