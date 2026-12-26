using System.Collections.ObjectModel;
using System.Net;
using System.Text;
using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Models;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.ViewModels
{
    /// <summary>
    /// TCP 会话：一路服务端监听或一路客户端连接。参数、日志、计数、已连接客户端与定时发送都归这一路自己。
    /// </summary>
    public partial class TcpSessionViewModel : TerminalSessionViewModelBase
    {
        private readonly ITcpServerService _service;
        private readonly IFileDialogService _fileDialogService;
        private readonly AppObserveModel _app;
        private string? _pollTarget;

        public TcpSessionViewModel(ITcpServerService service, INotificationService notificationService,
            IFileDialogService fileDialogService, AppObserveModel app) : base(notificationService)
        {
            _service = service;
            _fileDialogService = fileDialogService;
            _app = app;

            _service.BytesReceived += OnBytesReceived;
            _service.DataReceived += OnTextReceived;
            _service.DataSent += OnDataSent;
            _service.StatusChanged += OnStatusChanged;
            _service.ConnectionStateChanged += OnConnectionStateChanged;

            RefreshDisplayName();
            StatusText = ReadyText;
        }

        /// <summary>页面注入的端点冲突检查：与其它运行中的服务端会话互斥时返回 true。</summary>
        public Func<TcpSessionViewModel, BindEndpoint, bool>? EndpointConflictCheck { get; set; }

        public ITcpServerService Service => _service;

        public override bool IsActive => IsListening || IsConnected;

        private string _displayName = string.Empty;

        // 下拉项在每个属性变化时都会重读显示名，所以随输入更新并缓存，不在读取时格式化。
        public override string DisplayName => _displayName;

        private void RefreshDisplayName()
        {
            SetProperty(ref _displayName,
                LocalizationRegistry.Get(ModeIndex == 0 ? "Tcp.Status_Server" : "Tcp.Status_Client", Address, Port),
                nameof(DisplayName));
        }

        protected override string NotActiveMessageKey => "Tcp.Msg_NotActive";

        protected override string TimedSendErrorMessageKey => "Tcp.Msg_TimedSendError";

        private string ReadyText => LocalizationRegistry.Get(ModeIndex == 0 ? "Tcp.Status_ReadyServer" : "Tcp.Status_ReadyClient");

        public int ModeIndex
        {
            get;
            set
            {
                if (value is 0 or 1 && CanStart && SetProperty(ref field, value))
                {
                    RefreshDisplayName();
                    if (!IsActive) StatusText = ReadyText;
                }
            }
        }

        public string Address
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) RefreshDisplayName();
            }
        } = "127.0.0.1";

        public string Port
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) RefreshDisplayName();
            }
        } = "8080";

        /// <summary>服务端监听中；客户端会话连接后看 <see cref="IsConnected"/>。</summary>
        public bool IsListening
        {
            get;
            set
            {
                if (SetProperty(ref field, value))
                {
                    OnActiveChanged();
                    NotifyClientCommands();
                }
            }
        }

        public bool IsConnected
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) OnActiveChanged();
            }
        }

        public ObservableCollection<string> ConnectedClients => _service.ConnectedClients;

        /// <summary>服务端模式下选中的下挂客户端，发送时只发给它；为空表示发给全部。</summary>
        public string SelectedClient
        {
            get;
            set
            {
                if (SetProperty(ref field, value ?? string.Empty)) NotifyClientCommands();
            }
        } = string.Empty;

        private void NotifyClientCommands()
        {
            KickClientCommand.NotifyCanExecuteChanged();
            ClearClientSelectionCommand.NotifyCanExecuteChanged();
        }

        [RelayCommand(CanExecute = nameof(HasSelectedClient))]
        private void ClearClientSelection() => SelectedClient = string.Empty;

        private bool HasSelectedClient => IsListening && !string.IsNullOrEmpty(SelectedClient);

        public bool EnableFrameBreak
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) _service.EnableFrameBreak = value;
            }
        }

        public int FrameBreakInterval
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) _service.SetFrameBreakInterval(value);
            }
        } = 20;

        public override void RefreshCulture()
        {
            base.RefreshCulture();
            RefreshDisplayName();
            if (IsActive)
            {
                StatusDetail = DisplayName;
            }
            else
            {
                StatusText = ReadyText;
            }
        }

        public TcpSessionViewState ToState() => new()
        {
            Id = Id,
            ModeIndex = ModeIndex,
            Address = Address,
            Port = Port,
            SendText = SendText,
            IsHexSend = IsHexSend,
            IsHexDisplay = IsHexDisplay,
            EnableFrameBreak = EnableFrameBreak,
            FrameBreakInterval = FrameBreakInterval,
            PollInterval = PollInterval,
            EnableSendCount = EnableSendCount,
            SendCount = SendCount
        };

        public void ApplyState(TcpSessionViewState state)
        {
            RestoreId(state.Id);
            ModeIndex = state.ModeIndex == 1 ? 1 : 0;
            Address = state.Address ?? string.Empty;
            Port = state.Port ?? string.Empty;
            SendText = state.SendText ?? string.Empty;
            IsHexSend = state.IsHexSend;
            IsHexDisplay = state.IsHexDisplay;
            EnableFrameBreak = state.EnableFrameBreak;
            FrameBreakInterval = state.FrameBreakInterval <= 0 ? 20 : state.FrameBreakInterval;
            PollInterval = state.PollInterval <= 0 ? 1000 : state.PollInterval;
            EnableSendCount = state.EnableSendCount;
            SendCount = state.SendCount <= 0 ? 1 : state.SendCount;
        }

        protected override string DecodeBytes(byte[] bytes) => Encoding.UTF8.GetString(bytes);

        private void OnActiveChanged()
        {
            OnPropertyChanged(nameof(IsActive));
            if (IsActive)
            {
                ConnectionStatus = ConnectionStatus.Connected;
                StatusDetail = DisplayName;
                StartElapsed();
                return;
            }

            ConnectionStatus = ConnectionStatus.Idle;
            StatusDetail = string.Empty;
            StopElapsed();
            _pollTarget = null;
            CancelPolling();
        }

        /// <summary>服务端：选中了客户端就只发给它，没选中才发给全部已连接客户端；客户端：无目标。</summary>
        private string? ResolveTarget()
            => ModeIndex == 0 && !string.IsNullOrEmpty(SelectedClient) ? SelectedClient : null;

        protected override async Task SendManualCoreAsync()
        {
            if (string.IsNullOrEmpty(SendText)) return;
            if (!IsActive)
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get(
                    ModeIndex == 0 ? "Tcp.Msg_ServerNotStarted" : "Tcp.Msg_ClientNotConnected"));
                return;
            }

            int generation = ConnectionGeneration;
            try
            {
                await _service.SendAsync(SendText, IsHexSend, ResolveTarget(), ShutdownToken);
            }
            catch (Exception ex)
            {
                ReportSendFailure(generation, "Tcp.Msg_SendFail", ex);
            }
        }

        protected override Func<CancellationToken, ValueTask<bool>> CreatePollingSender()
        {
            // 目标在开始时确定：之后更换列表选择不影响进行中的定时发送，要换目标就停止后重新开始。
            string? target = ResolveTarget();
            _pollTarget = target;
            bool waitForClient = ModeIndex == 0 && target is null;
            string text = SendText;
            bool hex = IsHexSend;
            return async ct =>
            {
                // 未选定目标时保持等待。尚无客户端的节拍不能消耗发送次数。
                if (waitForClient && !_service.HasClients) return false;
                try
                {
                    await _service.SendAsync(text, hex, target, ct).ConfigureAwait(false);
                    return true;
                }
                catch (Exception ex) when (waitForClient && (ex is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
                    && _service.IsRunning && !_service.HasClients)
                {
                    // 客户端可能在检查与实际写入之间断开，广播继续等待下一次连接。
                    return false;
                }
            };
        }

        private void StopPollingIfTargetGone(string? endpoint)
        {
            if (!IsPolling || endpoint is null || _pollTarget != endpoint) return;
            _pollTarget = null;
            CancelPolling();
            Log.Append(LogKind.Warn, LocalizationRegistry.Get("Tcp.Msg_PollTargetGone", endpoint));
        }

        /// <summary>下挂客户端离开：清掉指向它的选择，否则服务端会一直"只发给"一个已不存在的客户端。</summary>
        private void OnClientLeft(string? endpoint)
        {
            if (endpoint is null) return;
            StopPollingIfTargetGone(endpoint);
            if (string.Equals(SelectedClient, endpoint, StringComparison.Ordinal))
            {
                SelectedClient = string.Empty;
            }
        }

        // 文本由每条 TCP 连接独立解码，HEX 仍直接使用原始字节。
        private void OnBytesReceived(byte[] bytes) => OnReceived(bytes, hasTextCallback: true);

        private void OnTextReceived(string text)
        {
            if (!IsHexDisplay) Log.EnqueueLine(LogKind.Rx, text);
        }

        protected override void OnHexDisplayChanged(bool hex)
        {
            if (hex) _service.DataReceived -= OnTextReceived;
            else _service.DataReceived += OnTextReceived;
        }

        private void OnDataSent(byte[] bytes) => OnSent(bytes);

        private void OnStatusChanged(string status) => PostStatusText(status);

        private void OnConnectionStateChanged(object? sender, ConnectionEventArgs e)
        {
            DispatchConnectionEvent(() =>
            {
                switch (e.Type)
                {
                    case ConnectionEventType.Connected:
                        if (!_service.IsRunning) return;
                        Log.Append(LogKind.System, e.Message);
                        break;
                    case ConnectionEventType.Disconnected:
                        if (_service.IsRunning) return;
                        IsListening = false;
                        IsConnected = false;
                        CancelPolling();
                        Log.Append(LogKind.System, e.Message);
                        break;
                    case ConnectionEventType.ClientConnected:
                        Log.Append(LogKind.System, e.Message);
                        break;
                    case ConnectionEventType.ClientDisconnected:
                        Log.Append(LogKind.System, e.Message);
                        OnClientLeft(e.Endpoint);
                        break;
                    case ConnectionEventType.Lost:
                        // 服务端下挂的单个客户端出错时带 Endpoint，监听本身没有停。
                        if (ModeIndex == 0 && e.Endpoint is not null)
                        {
                            Log.Append(LogKind.Error, e.Message);
                            OnClientLeft(e.Endpoint);
                            break;
                        }
                        IsListening = false;
                        IsConnected = false;
                        CancelPolling();
                        Log.Append(LogKind.Error, e.Message);
                        break;
                    case ConnectionEventType.PingTimeout:
                        Log.Append(LogKind.Warn, e.Message);
                        break;
                    case ConnectionEventType.Error:
                        if (!IsActive) ConnectionStatus = ConnectionStatus.Error;
                        Log.Append(LogKind.Error, e.Message);
                        break;
                }
            });
        }

        protected override void NotifyConnectionCommands()
        {
            StartCommand.NotifyCanExecuteChanged();
            StopCommand.NotifyCanExecuteChanged();
        }

        [RelayCommand(CanExecute = nameof(CanStart), AllowConcurrentExecutions = true)]
        private async Task Start()
        {
            if (!CanStart) return;
            if (!int.TryParse(Port, out int portNum) || portNum < 1 || portNum > 65535)
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get("Tcp.Msg_InvalidPort"));
                return;
            }

            if (string.IsNullOrWhiteSpace(Address) || (ModeIndex == 0 && !IPAddress.TryParse(Address, out _)))
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get("Session.Msg_InvalidAddress"));
                return;
            }

            var endpoint = BindEndpoint.ForTcp(Address, portNum);
            if (ModeIndex == 0 && EndpointConflictCheck?.Invoke(this, endpoint) == true)
            {
                var conflict = LocalizationRegistry.Get("Tcp.Msg_EndpointInUse", endpoint.ToString());
                Log.Append(LogKind.Error, conflict);
                ConnectionStatus = ConnectionStatus.Error;
                RaiseFault(conflict);
                return;
            }

            bool server = ModeIndex == 0;
            string address = Address;
            await StartConnectionAsync(_app.Preferences.ConnectionTimeoutSec, async ct =>
            {
                if (server) await _service.StartServerAsync(address, portNum, ct);
                else await _service.ConnectClientAsync(address, portNum, ct);
                return _service.IsRunning;
            }, running =>
            {
                if (server) IsListening = running;
                else IsConnected = running;
            }, "Tcp.Msg_Timeout", "Tcp.Msg_StartFail");
        }

        [RelayCommand(CanExecute = nameof(IsStartingOrActive))]
        private void Stop()
        {
            CancelConnection();
            SelectedClient = string.Empty;
            if (ModeIndex == 0)
            {
                _service.StopServer();
                IsListening = false;
            }
            else
            {
                _service.DisconnectClient();
                IsConnected = false;
            }
        }

        [RelayCommand(CanExecute = nameof(HasSelectedClient))]
        private void KickClient()
        {
            if (!HasSelectedClient)
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get("Tcp.Msg_NoClientSelected"));
                return;
            }
            _service.DisconnectClient(SelectedClient);
            SelectedClient = string.Empty;
        }

        [RelayCommand]
        private async Task SaveData()
        {
            await SaveSessionLogAsync(_fileDialogService, "Tcp");
        }

        protected override Task StopTransportAsync() => _service.StopAsync();

        public override void Shutdown()
        {
            base.Shutdown();
            IsConnected = false;
            IsListening = false;
            _service.BytesReceived -= OnBytesReceived;
            _service.DataReceived -= OnTextReceived;
            _service.DataSent -= OnDataSent;
            _service.StatusChanged -= OnStatusChanged;
            _service.ConnectionStateChanged -= OnConnectionStateChanged;
        }
    }
}
