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
    /// UDP 会话：一路本地绑定（普通或组播）。模式、本地地址/端口与组播地址决定绑定了什么，运行中冻结；
    /// 远程地址/端口与组播端口只是发送目标，运行中也能改。日志、计数与定时发送都归这一路自己。
    /// </summary>
    public partial class UdpSessionViewModel : TerminalSessionViewModelBase
    {
        private readonly IUdpService _service;
        private readonly IFileDialogService _fileDialogService;
        private readonly AppObserveModel _app;
        private string _displayName = string.Empty;

        public UdpSessionViewModel(IUdpService service, INotificationService notificationService,
            IFileDialogService fileDialogService, AppObserveModel app) : base(notificationService)
        {
            _service = service;
            _fileDialogService = fileDialogService;
            _app = app;

            _service.BytesReceived += OnBytesReceived;
            _service.DataSent += OnDataSent;
            _service.StatusChanged += OnStatusChanged;
            _service.ConnectionStateChanged += OnConnectionStateChanged;

            RefreshDisplayName();
            StatusText = ReadyText;
        }

        /// <summary>页面注入的端点冲突检查：与其它运行中的会话互斥时返回 true。</summary>
        public Func<UdpSessionViewModel, BindEndpoint, bool>? EndpointConflictCheck { get; set; }

        public IUdpService Service => _service;

        public override bool IsActive => IsRunning;

        // 共享的下拉项模板只有名称一行，发送目标并入显示名；随输入更新并缓存，不在读取时拼接。
        public override string DisplayName => _displayName;

        private void RefreshDisplayName()
        {
            string local = $"{LocalAddress}:{LocalPort}";
            string name = IsMulticast
                ? $"{local} → {LocalizationRegistry.Get("Udp.Label_MulticastSummary", MulticastAddress, MulticastPort)}"
                : $"{local} → {RemoteAddress}:{RemotePort}";
            if (SetProperty(ref _displayName, name, nameof(DisplayName)) && IsRunning) StatusDetail = name;
        }

        protected override string NotActiveMessageKey => "Udp.Msg_NotStarted";

        protected override string TimedSendErrorMessageKey => "Udp.Msg_TimedSendError";

        private string ReadyText => LocalizationRegistry.Get("Udp.Status_Ready");

        public int ModeIndex
        {
            get;
            set
            {
                if (value is 0 or 1 && CanStart && SetProperty(ref field, value))
                {
                    OnPropertyChanged(nameof(IsMulticast));
                    RefreshDisplayName();
                }
            }
        }

        /// <summary>组播模式（<see cref="ModeIndex"/> = 1）；普通模式为 false。</summary>
        public bool IsMulticast => ModeIndex == 1;

        public string LocalAddress
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) RefreshDisplayName();
            }
        } = "0.0.0.0";

        public string LocalPort
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) RefreshDisplayName();
            }
        } = "8080";

        public string MulticastAddress
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) RefreshDisplayName();
            }
        } = "239.0.0.1";

        public string MulticastPort
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) RefreshDisplayName();
            }
        } = "8080";

        public string RemoteAddress
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) RefreshDisplayName();
            }
        } = "127.0.0.1";

        public string RemotePort
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) RefreshDisplayName();
            }
        } = "9090";

        public bool IsRunning
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) OnRunningChanged();
            }
        }

        public override void RefreshCulture()
        {
            base.RefreshCulture();
            RefreshDisplayName();
            if (IsRunning)
            {
                StatusDetail = DisplayName;
            }
            else
            {
                StatusText = ReadyText;
            }
        }

        public UdpSessionViewState ToState() => new()
        {
            Id = Id,
            ModeIndex = ModeIndex,
            LocalAddress = LocalAddress,
            LocalPort = LocalPort,
            MulticastAddress = MulticastAddress,
            MulticastPort = MulticastPort,
            RemoteAddress = RemoteAddress,
            RemotePort = RemotePort,
            SendText = SendText,
            IsHexSend = IsHexSend,
            IsHexDisplay = IsHexDisplay,
            PollInterval = PollInterval,
            EnableSendCount = EnableSendCount,
            SendCount = SendCount
        };

        public void ApplyState(UdpSessionViewState state)
        {
            RestoreId(state.Id);
            ModeIndex = state.ModeIndex == 1 ? 1 : 0;
            LocalAddress = state.LocalAddress ?? string.Empty;
            LocalPort = state.LocalPort ?? string.Empty;
            MulticastAddress = state.MulticastAddress ?? string.Empty;
            MulticastPort = state.MulticastPort ?? string.Empty;
            RemoteAddress = state.RemoteAddress ?? string.Empty;
            RemotePort = state.RemotePort ?? string.Empty;
            SendText = state.SendText ?? string.Empty;
            IsHexSend = state.IsHexSend;
            IsHexDisplay = state.IsHexDisplay;
            PollInterval = state.PollInterval <= 0 ? 1000 : state.PollInterval;
            EnableSendCount = state.EnableSendCount;
            SendCount = state.SendCount <= 0 ? 1 : state.SendCount;
        }

        protected override string DecodeBytes(byte[] bytes) => Encoding.UTF8.GetString(bytes);

        private void OnRunningChanged()
        {
            OnPropertyChanged(nameof(IsActive));
            if (IsRunning)
            {
                ConnectionStatus = ConnectionStatus.Connected;
                StatusDetail = DisplayName;
                StartElapsed();
                return;
            }

            ConnectionStatus = ConnectionStatus.Idle;
            StatusDetail = string.Empty;
            StopElapsed();
            CancelPolling();
        }

        /// <summary>组播发往组播地址与组播端口；普通模式发往远程地址与端口。</summary>
        private bool TryResolveTarget(out string address, out int port)
        {
            address = IsMulticast ? MulticastAddress : RemoteAddress;
            if (!int.TryParse(IsMulticast ? MulticastPort : RemotePort, out port) || port is < 1 or > 65535)
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get("Udp.Msg_InvalidRemotePort"));
                return false;
            }
            if (IsMulticast ? !BindEndpoint.IsMulticastAddress(address) : !IPAddress.TryParse(address, out _))
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get(IsMulticast
                    ? "Udp.Msg_InvalidMulticast" : "Session.Msg_InvalidAddress"));
                return false;
            }
            return true;
        }

        protected override async Task SendManualCoreAsync()
        {
            if (string.IsNullOrEmpty(SendText)) return;
            if (!IsActive)
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get(NotActiveMessageKey));
                return;
            }

            if (!TryResolveTarget(out var address, out var port)) return;
            int generation = ConnectionGeneration;
            try
            {
                await _service.SendAsync(SendText, IsHexSend, address, port, ShutdownToken);
            }
            catch (Exception ex)
            {
                ReportSendFailure(generation, "Udp.Msg_SendFail", ex);
            }
        }

        protected override Func<CancellationToken, ValueTask<bool>>? CreatePollingSender()
        {
            // 目标在开始时确定：之后修改远程或组播端口不影响进行中的定时发送，要换目标就停止后重新开始。
            if (!TryResolveTarget(out var address, out var port)) return null;
            string text = SendText;
            bool hex = IsHexSend;
            return async ct =>
            {
                await _service.SendAsync(text, hex, address, port, ct).ConfigureAwait(false);
                return true;
            };
        }

        private void OnBytesReceived(byte[] bytes) => OnReceived(bytes);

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
                        IsRunning = false;
                        CancelPolling();
                        Log.Append(LogKind.System, e.Message);
                        break;
                    case ConnectionEventType.Lost:
                        if (_service.IsRunning) return;
                        IsRunning = false;
                        CancelPolling();
                        Log.Append(LogKind.Error, e.Message);
                        break;
                    case ConnectionEventType.Error:
                        if (!IsRunning) ConnectionStatus = ConnectionStatus.Error;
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
            if (!int.TryParse(LocalPort, out int localPort) || localPort < 1 || localPort > 65535)
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get("Udp.Msg_InvalidLocalPort"));
                return;
            }

            if (!IPAddress.TryParse(LocalAddress, out _))
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get("Session.Msg_InvalidAddress"));
                return;
            }
            string? multicastAddress = IsMulticast ? MulticastAddress : null;
            int? multicastPort = IsMulticast && int.TryParse(MulticastPort, out int multicast) ? multicast : null;
            if (IsMulticast && !BindEndpoint.IsMulticastAddress(multicastAddress))
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get("Udp.Msg_InvalidMulticast"));
                return;
            }

            var endpoint = BindEndpoint.ForUdp(LocalAddress, localPort);
            if (EndpointConflictCheck?.Invoke(this, endpoint) == true)
            {
                var conflict = LocalizationRegistry.Get("Udp.Msg_EndpointInUse", endpoint.ToString());
                Log.Append(LogKind.Error, conflict);
                ConnectionStatus = ConnectionStatus.Error;
                RaiseFault(conflict);
                return;
            }

            string address = LocalAddress;
            await StartConnectionAsync(_app.Preferences.ConnectionTimeoutSec, async ct =>
            {
                await _service.StartAsync(address, localPort, multicastAddress, multicastPort, ct);
                return _service.IsRunning;
            }, running => IsRunning = running, "Udp.Msg_StartTimeout", "Udp.Msg_StartFail");
        }

        [RelayCommand(CanExecute = nameof(IsStartingOrActive))]
        private void Stop()
        {
            CancelConnection();
            _service.Stop();
            IsRunning = false;
        }

        [RelayCommand]
        private async Task SaveData()
        {
            await SaveSessionLogAsync(_fileDialogService, "Udp");
        }

        protected override Task StopTransportAsync() => _service.StopAsync();

        public override void Shutdown()
        {
            base.Shutdown();
            IsRunning = false;
            _service.BytesReceived -= OnBytesReceived;
            _service.DataSent -= OnDataSent;
            _service.StatusChanged -= OnStatusChanged;
            _service.ConnectionStateChanged -= OnConnectionStateChanged;
        }
    }
}
