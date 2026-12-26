using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.Utils;
using Lang.Avalonia;

namespace FancyToolAva.ViewModels
{
    /// <summary>三种通信页面复用同一套日志与发送控件，所有值均来自当前页面和当前会话。</summary>
    public interface ITerminalWorkspace
    {
        TerminalSessionViewModelBase? CurrentSession { get; }
        LogBuffer? DisplayedLog { get; }
        bool IsMergedLog { get; set; }
        bool FollowLog { get; set; }
        string ScrollActionText { get; }
        int BufferUsageCount { get; }
        int BufferUsageMax { get; }
        string BufferEvictedText { get; }
        bool SendToAll { get; set; }
        IRelayCommand ToggleScrollCommand { get; }
        IRelayCommand ClearLogCommand { get; }
        IAsyncRelayCommand SaveLogCommand { get; }
        IAsyncRelayCommand SendCommand { get; }
    }

    /// <summary>
    /// 终端类调试页面的公共部分：会话集合、会话选择下拉、合并日志、聚合状态和页面级命令。
    /// 页面一次只显示一路；切换只改变显示对象，其它会话的收发与定时发送不受影响。
    /// </summary>
    /// <typeparam name="TSession">页面管理的会话类型。</typeparam>
    public abstract partial class TerminalPageViewModelBase<TSession> : ViewModelBase, ITerminalWorkspace, IShutdownParticipant, IDisposable
        where TSession : TerminalSessionViewModelBase
    {
        private const int MergedLogMaxLines = 20_000;
        private const string MergedLogKeyPrefix = "MergedLog";

        private readonly TerminalTicker _ticker;
        private readonly Dictionary<TSession, SessionChoiceItem> _choiceBySession = [];
        private readonly HashSet<string> _sessionIds = new(StringComparer.Ordinal);
        private readonly TerminalOperations _operations = new();
        private readonly CancellationTokenSource _shutdown = new();
        private Task? _stopTask;
        private bool _disposed;
        private bool _suppressChoice;
        private SessionChoiceItem? _selectedChoice;
        private TSession? _currentSession;
        private bool _sendToAll;
        private bool _isMergedLog;
        private bool _canCloseCached = true;

        protected bool IsStopping => _disposed || _shutdown.IsCancellationRequested;

        protected readonly INotificationService _notificationService;
        protected readonly IFileDialogService _fileDialogService;

        protected TerminalPageViewModelBase(TerminalTicker ticker, INotificationService notificationService,
            IFileDialogService fileDialogService)
        {
            _ticker = ticker;
            _notificationService = notificationService;
            _fileDialogService = fileDialogService;

            MergedLog.MaxLines = MergedLogMaxLines;
            MergedLog.PropertyChanged += OnLogPropertyChanged;

            _ticker.FastTick += FlushAllSessions;
            _ticker.SlowTick += TickSessions;
            I18nManager.Instance.CultureChanged += OnCultureChanged;
        }

        /// <summary>聚合状态文案，例如"已连接 1 / 3 会话"。</summary>
        public abstract string AggregateText { get; }

        /// <summary>没有存档时创建页面的首个会话。</summary>
        protected abstract void InitializeDefaultSession();

        /// <summary>选中下拉里的新建项时创建会话；<paramref name="payload"/> 为新建项携带的默认值。</summary>
        protected abstract TSession? CreateSession(string? payload);

        /// <summary>关闭会话并释放它占用的资源，最后把它移出 <see cref="Sessions"/>。</summary>
        protected abstract void RemoveSession(TSession session);

        /// <summary>同步下拉末尾的"新建"项：会话项在前，新建项在后。</summary>
        protected abstract void SyncAddItems();

        /// <summary>保存当前会话的日志。</summary>
        protected abstract Task SaveCurrentSessionLogAsync();

        public ObservableCollection<TSession> Sessions { get; } = [];

        public ObservableCollection<SessionChoiceItem> Choices { get; } = [];

        public LogBuffer MergedLog { get; } = new(autoFlush: false);

        TerminalSessionViewModelBase? ITerminalWorkspace.CurrentSession => CurrentSession;

        public TSession? CurrentSession
        {
            get => _currentSession;
            protected set
            {
                if (ReferenceEquals(_currentSession, value)) return;
                _currentSession = value;
                // 会话数量与选中项变化都会改变后台日志配额。恢复多路存档时只在最终选择时分配一次。
                foreach (var session in Sessions)
                    session.SetActive(ReferenceEquals(session, value), Sessions.Count - 1);
                _currentSession?.MarkRead();
                OnPropertyChanged();
                OnPropertyChanged(string.Empty);
                SelectChoice(value);
                RefreshAggregate();
            }
        }

        public SessionChoiceItem? SelectedChoice
        {
            get => _selectedChoice;
            set
            {
                if (IsStopping || _suppressChoice) return;

                if (value is null)
                {
                    // ItemsSource 变更（选中项被移出集合）时控件会先推 null。
                    // 这里不把 null 写回字段，改为重新推送当前会话的选中项，避免收起框变空。
                    ReassertSelection();
                    return;
                }

                if (ReferenceEquals(_selectedChoice, value)) return;

                _selectedChoice = value;
                OnPropertyChanged();

                if (value.Session is { } session)
                {
                    CurrentSession = (TSession)session;
                    return;
                }

                // 这里正处在 ComboBox 选中变更的回调中：现在改下拉集合会让控件重入并记错上一次选中项，下一次选"新建"不再通知，推迟到回调之后。
                Dispatcher.UIThread.Post(() => AddSessionFromChoice(value));
            }
        }

        private void AddSessionFromChoice(SessionChoiceItem choice)
        {
            // 推迟期间已切到别的会话则放弃新建。
            if (IsStopping || !ReferenceEquals(_selectedChoice, choice)) return;

            var created = CreateSession(choice.AddPayload);
            SyncChoiceItems();
            if (created is not null)
            {
                SelectChoice(created, reassert: true);
            }
        }

        /// <summary>勾选后发送给全部活跃会话，否则只发给当前会话。</summary>
        public bool SendToAll
        {
            get => _sendToAll;
            set
            {
                if (SetProperty(ref _sendToAll, value))
                {
                    NotifySendCommand();
                }
            }
        }

        public int TotalSessions => Sessions.Count;

        public int ActiveCount => Sessions.Count(s => s.IsActive);

        public bool IsAnyActive => Sessions.Any(s => s.IsActive);

        public bool HasSessionsToStop => Sessions.Any(static session => session.IsStartingOrActive);

        public bool CanSend => !IsStopping && (SendToAll
            ? Sessions.Any(static session => session.IsActive && session.HasPayload)
            : CurrentSession is { IsActive: true, HasPayload: true });

        private void NotifySendCommand()
        {
            OnPropertyChanged(nameof(CanSend));
            SendCommand.NotifyCanExecuteChanged();
        }

        public bool CanCloseSession => !IsStopping && Sessions.Count > 1;

        public bool IsMergedLog
        {
            get => _isMergedLog;
            set
            {
                if (!SetProperty(ref _isMergedLog, value)) return;
                OnPropertyChanged(nameof(DisplayedLog));
                OnPropertyChanged(nameof(BufferUsageCount));
                OnPropertyChanged(nameof(BufferUsageMax));
                OnPropertyChanged(nameof(BufferEvictedText));
            }
        }

        public bool FollowLog
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) OnPropertyChanged(nameof(ScrollActionText));
            }
        } = true;

        public string ScrollActionText => LocalizationRegistry.Get(
            FollowLog ? "Session.Button_PauseScroll" : "Session.Button_ResumeScroll");

        [RelayCommand]
        private void ToggleScroll() => FollowLog = !FollowLog;

        public LogBuffer? DisplayedLog => _isMergedLog ? MergedLog : CurrentSession?.Log;

        public int BufferUsageCount => DisplayedLog?.Count ?? 0;

        public int BufferUsageMax => DisplayedLog?.MaxLines ?? 0;

        public string BufferEvictedText => DisplayedLog is { EvictedRows: > 0 } log
            ? " · " + LocalizationRegistry.Get("Session.Label_EvictedRows", log.EvictedRows)
            : string.Empty;

        /// <summary>把会话加入页面：订阅它的状态与日志，按需切换为当前会话。</summary>
        protected void RegisterSession(TSession session, bool select = true)
        {
            session.RegisterUniqueId(_sessionIds);
            session.Faulted += OnSessionFaulted;
            session.PropertyChanged += OnSessionPropertyChanged;
            session.LogSink = OnSessionLog;
            session.Log.PropertyChanged += OnLogPropertyChanged;
            Sessions.Add(session);
            // 批量恢复时只在最后一次性选中并刷新，避免每加入一路就遍历所有会话。
            if (select) CurrentSession = session;
        }

        /// <summary>解绑会话的事件并停止它的后台任务，供 <see cref="RemoveSession"/> 使用。</summary>
        protected void DetachSession(TSession session)
        {
            _sessionIds.Remove(session.Id);
            session.PropertyChanged -= OnSessionPropertyChanged;
            session.Faulted -= OnSessionFaulted;
            session.Log.PropertyChanged -= OnLogPropertyChanged;
            _ = _operations.Track(session.StopAsync());
        }

        /// <summary>
        /// 增量同步下拉项：不整表 Clear（Clear 会让 ComboBox 把 SelectedItem 置空，
        /// 且新实例不在旧集合里，收起框会停在"未选中"状态）。
        /// </summary>
        protected void SyncChoiceItems()
        {
            _suppressChoice = true;
            try
            {
                foreach (var pair in _choiceBySession.ToArray())
                {
                    if (Sessions.Contains(pair.Key)) continue;
                    Choices.Remove(pair.Value);
                    pair.Value.Detach();
                    _choiceBySession.Remove(pair.Key);
                }

                int addIndex = IndexOfFirstAddItem();
                foreach (var session in Sessions)
                {
                    if (_choiceBySession.ContainsKey(session)) continue;
                    var item = SessionChoiceItem.ForSession(session);
                    _choiceBySession[session] = item;
                    if (addIndex >= 0) Choices.Insert(addIndex++, item);
                    else Choices.Add(item);
                }

                SyncAddItems();
            }
            finally
            {
                _suppressChoice = false;
            }
        }

        private int IndexOfFirstAddItem()
        {
            for (int i = 0; i < Choices.Count; i++)
            {
                if (Choices[i].IsAddItem) return i;
            }
            return -1;
        }

        private SessionChoiceItem? FindItem(TSession? session)
        {
            if (session is null) return null;
            return _choiceBySession.TryGetValue(session, out var item) ? item : null;
        }

        protected void SelectChoice(TSession? session, bool reassert = false)
        {
            var item = FindItem(session);
            if (item is null) return;

            if (!ReferenceEquals(_selectedChoice, item))
            {
                _selectedChoice = item;
                OnPropertyChanged(nameof(SelectedChoice));
            }

            if (!reassert) return;

            // 集合刚变更过时，ComboBox 可能在本帧稍后才把 SelectedItem 复位；
            // 再推一次（含下一帧）保证收起框落在当前会话上。
            OnPropertyChanged(nameof(SelectedChoice));
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsStopping) OnPropertyChanged(nameof(SelectedChoice));
            });
        }

        private void ReassertSelection()
        {
            var item = FindItem(_currentSession);
            if (item is null) return;

            _selectedChoice = item;
            OnPropertyChanged(nameof(SelectedChoice));
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsStopping) OnPropertyChanged(nameof(SelectedChoice));
            });
        }

        protected void RefreshAggregate()
        {
            bool canClose = CanCloseSession;
            if (canClose != _canCloseCached)
            {
                _canCloseCached = canClose;
                OnPropertyChanged(nameof(CanCloseSession));
                CloseSessionCommand.NotifyCanExecuteChanged();
            }
            OnPropertyChanged(nameof(TotalSessions));
            OnPropertyChanged(nameof(ActiveCount));
            OnPropertyChanged(nameof(IsAnyActive));
            OnPropertyChanged(nameof(HasSessionsToStop));
            NotifySendCommand();
            OnPropertyChanged(nameof(AggregateText));
        }

        private void FlushAllSessions()
        {
            // 后台列表不直接渲染，每帧共享刷新预算。选中后立即恢复前台刷新速度。
            int inactiveBatch = Math.Clamp(1024 / Math.Max(1, Sessions.Count - 1), 1, 512);
            foreach (var session in Sessions)
            {
                session.FlushCounters();
                session.FlushLog(inactiveBatch);
            }
            MergedLog.FlushBatch();
        }

        private void TickSessions()
        {
            foreach (var session in Sessions)
            {
                session.UpdateElapsed();
            }
        }

        private void OnLogPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!ReferenceEquals(sender, DisplayedLog)) return;
            if (e.PropertyName == nameof(LogBuffer.Count)) OnPropertyChanged(nameof(BufferUsageCount));
            if (e.PropertyName == nameof(LogBuffer.EvictedRows)) OnPropertyChanged(nameof(BufferEvictedText));
        }

        private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(TerminalSessionViewModelBase.IsActive))
            {
                RefreshAggregate();
            }
            else if (e.PropertyName == nameof(TerminalSessionViewModelBase.IsStartingOrActive))
            {
                OnPropertyChanged(nameof(HasSessionsToStop));
            }
            else if (e.PropertyName == nameof(TerminalSessionViewModelBase.HasPayload)
                && (SendToAll || ReferenceEquals(sender, CurrentSession)))
            {
                NotifySendCommand();
            }
        }

        private void OnSessionFaulted(TerminalSessionViewModelBase session, string message)
        {
            // 回调可能来自线程池线程，通知回 UI 线程发布；是否弹提示按触发时刻是否为当前会话决定。
            bool isCurrent = ReferenceEquals(session, _currentSession);
            if (Dispatcher.UIThread.CheckAccess())
            {
                PublishFault(isCurrent, message);
                return;
            }

            Dispatcher.UIThread.Post(() => PublishFault(isCurrent, message));
        }

        private void PublishFault(bool isCurrent, string message)
        {
            if (IsStopping) return;
            RefreshAggregate();
            if (isCurrent)
            {
                _notificationService.ShowError(message);
            }
        }

        private void OnSessionLog(TerminalSessionViewModelBase session, LogKind kind, string text)
        {
            MergedLog.Enqueue(kind, $"[{session.DisplayName}] {text}");
        }

        private void OnCultureChanged(object? sender, EventArgs e)
        {
            OnPropertyChanged(nameof(AggregateText));
            OnPropertyChanged(nameof(BufferEvictedText));
            OnPropertyChanged(nameof(ScrollActionText));
            foreach (var session in Sessions)
            {
                session.RefreshCulture();
            }
            foreach (var choice in Choices)
            {
                choice.Refresh();
            }
        }

        [RelayCommand]
        private void ClearLog()
        {
            if (_isMergedLog)
            {
                MergedLog.Clear();
                return;
            }
            CurrentSession?.ClearCommand.Execute(null);
        }

        [RelayCommand]
        private async Task SaveLog()
        {
            if (IsStopping) return;
            if (_isMergedLog)
            {
                await _operations.Track(LogFileHelper.SaveAsync(
                    MergedLog, _fileDialogService, _notificationService, MergedLogKeyPrefix, _shutdown.Token));
                return;
            }
            await SaveCurrentSessionLogAsync();
        }

        [RelayCommand(CanExecute = nameof(CanCloseSession))]
        private void CloseSession()
        {
            var session = CurrentSession;
            if (session is null) return;
            if (!CanCloseSession) return;

            int index = Sessions.IndexOf(session);
            RemoveSession(session);
            SyncChoiceItems();

            if (Sessions.Count == 0)
            {
                RefreshAggregate();
                InitializeDefaultSession();
                return;
            }

            CurrentSession = Sessions[Math.Clamp(index, 0, Sessions.Count - 1)];
            SelectChoice(CurrentSession, reassert: true);
        }

        [RelayCommand(CanExecute = nameof(CanSend))]
        private async Task Send()
        {
            if (!CanSend) return;
            if (SendToAll)
            {
                // 在同一轮 UI 调用中捕获各路发送参数；某一路出现背压时其余会话仍独立发出。
                var active = Sessions.Where(static s => s.IsActive && s.HasPayload).ToArray();
                await Task.WhenAll(active.Select(static s => s.SendManualAsync()));
                return;
            }

            if (CurrentSession is { } current)
            {
                await current.SendManualAsync();
            }
        }

        protected virtual Task StopPageOperationsAsync() => Task.CompletedTask;

        /// <summary>先阻止新工作并取消所有会话，再一起等待在途 I/O，包括已从列表移除的会话。</summary>
        public Task StopAsync() => _stopTask ??= StopCoreAsync();

        private Task StopCoreAsync()
        {
            _shutdown.Cancel();
            _ticker.FastTick -= FlushAllSessions;
            _ticker.SlowTick -= TickSessions;
            I18nManager.Instance.CultureChanged -= OnCultureChanged;
            MergedLog.PropertyChanged -= OnLogPropertyChanged;
            foreach (var session in Sessions)
                _ = _operations.Track(session.StopAsync());
            _ = _operations.Track(StopPageOperationsAsync());
            if (SaveLogCommand.ExecutionTask is { } saving) _ = _operations.Track(saving);
            if (SendCommand.ExecutionTask is { } sending) _ = _operations.Track(sending);
            RefreshAggregate();
            return _operations.DrainAsync();
        }

        /// <summary>页面按单例运行。仅在容器退出时关闭，导航离开保留连接。</summary>
        public virtual void Dispose()
        {
            if (_disposed) return;
            _ = StopAsync();
            _disposed = true;
            _shutdown.Dispose();
            foreach (var item in _choiceBySession.Values) item.Detach();
            _choiceBySession.Clear();
            foreach (var session in Sessions.ToArray())
            {
                try { RemoveSession(session); }
                catch (Exception ex) { Serilog.Log.Warning(ex, "关闭通信会话失败 {SessionId}", session.Id); }
            }
            MergedLog.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
