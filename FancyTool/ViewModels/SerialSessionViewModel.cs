using System.IO.Ports;
using System.Text;
using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Models;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.ViewModels
{
    /// <summary>
    /// 单个串口会话：一份参数、一份日志、一个物理端口的收发。多路会话由页面 VM 编队。
    /// </summary>
    public partial class SerialSessionViewModel : TerminalSessionViewModelBase
    {
        public static readonly string[] BaudRates =
        [
            "9600", "19200", "38400", "57600",
            "115200", "230400", "460800", "921600"
        ];

        public static readonly string[] Parities = ["None", "Odd", "Even", "Mark", "Space"];
        public static readonly string[] DataBitsList = ["5", "6", "7", "8"];
        public static readonly string[] StopBitsList = ["1", "1.5", "2"];
        public static readonly string[] Encodings = ["Auto", "UTF8", "ASCII", "GB2312"];

        private readonly ISerialPortService _session;
        private readonly IFileDialogService _fileDialogService;
        private readonly AppObserveModel _app;
        private readonly Lock _decodeGate = new();
        private TerminalTextDecoder? _receiveDecoder;
        private Encoding? _cachedEncoding;
        private int _cachedEncodingIndex = -1;

        /// <summary>端口是否被本进程其它会话占用；由页面 VM 注入。</summary>
        public Func<SerialSessionViewModel, string, bool>? PortConflictCheck { get; set; }

        public SerialSessionViewModel(ISerialPortService session, INotificationService notificationService,
            IFileDialogService fileDialogService, AppObserveModel app) : base(notificationService)
        {
            _session = session;
            _fileDialogService = fileDialogService;
            _app = app;

            _session.BytesReceived += OnBytesReceived;
            _session.DataSent += OnDataSent;
            _session.StatusChanged += OnStatusChanged;
            _session.ConnectionStateChanged += OnConnectionStateChanged;
        }

        public override bool IsActive => IsConnected;

        public override string DisplayName => string.IsNullOrWhiteSpace(Alias) ? SelectedPort : Alias;

        protected override string NotActiveMessageKey => "Serial.Msg_NotConnected";

        protected override string TimedSendErrorMessageKey => "Serial.Msg_TimedSendError";

        public string SelectedPort
        {
            get;
            set
            {
                if (SetProperty(ref field, value))
                {
                    OnPropertyChanged(nameof(DisplayName));
                }
            }
        } = string.Empty;

        public string Alias
        {
            get;
            set
            {
                if (SetProperty(ref field, value))
                {
                    OnPropertyChanged(nameof(DisplayName));
                }
            }
        } = string.Empty;

        public int BaudRateIndex
        {
            get;
            set
            {
                if ((uint)value < BaudRates.Length) SetProperty(ref field, value);
            }
        }

        public int ParityIndex
        {
            get;
            set
            {
                if ((uint)value < Parities.Length) SetProperty(ref field, value);
            }
        }

        public int DataBitsIndex
        {
            get;
            set
            {
                if ((uint)value < DataBitsList.Length) SetProperty(ref field, value);
            }
        } = 3;

        public int StopBitsIndex
        {
            get;
            set
            {
                if ((uint)value < StopBitsList.Length) SetProperty(ref field, value);
            }
        }

        public int EncodingIndex
        {
            get;
            set
            {
                if ((uint)value < Encodings.Length && SetProperty(ref field, value))
                {
                    ResetReceiveDecoder();
                    if (value == 0) IsHexDisplay = false;
                }
            }
        }

        public int FrameBreakInterval
        {
            get;
            set
            {
                if (SetProperty(ref field, value))
                {
                    _session.SetFrameBreakInterval(value);
                }
            }
        } = 20;

        public bool IsRtsEnabled
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) ApplyHandshake();
            }
        }

        public bool IsDtrEnabled
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) ApplyHandshake();
            }
        }

        public bool IsConnected
        {
            get;
            set
            {
                if (SetProperty(ref field, value)) OnIsConnectedChanged(value);
            }
        }

        public SerialSessionViewState ToState() => new()
        {
            Id = Id,
            Alias = Alias,
            PortName = SelectedPort,
            BaudRateIndex = BaudRateIndex,
            ParityIndex = ParityIndex,
            DataBitsIndex = DataBitsIndex,
            StopBitsIndex = StopBitsIndex,
            EncodingIndex = EncodingIndex,
            FrameBreakInterval = FrameBreakInterval,
            IsHexSend = IsHexSend,
            IsHexDisplay = IsHexDisplay,
            IsRtsEnabled = IsRtsEnabled,
            IsDtrEnabled = IsDtrEnabled,
            PollInterval = PollInterval,
            EnableSendCount = EnableSendCount,
            SendCount = SendCount,
            SendText = SendText
        };

        public void ApplyState(SerialSessionViewState state)
        {
            RestoreId(state.Id);
            Alias = state.Alias ?? string.Empty;
            SelectedPort = state.PortName ?? string.Empty;
            BaudRateIndex = Math.Clamp(state.BaudRateIndex, 0, BaudRates.Length - 1);
            ParityIndex = Math.Clamp(state.ParityIndex, 0, Parities.Length - 1);
            DataBitsIndex = Math.Clamp(state.DataBitsIndex, 0, DataBitsList.Length - 1);
            StopBitsIndex = Math.Clamp(state.StopBitsIndex, 0, StopBitsList.Length - 1);
            EncodingIndex = Math.Clamp(state.EncodingIndex, 0, Encodings.Length - 1);
            FrameBreakInterval = state.FrameBreakInterval <= 0 ? 20 : state.FrameBreakInterval;
            IsHexSend = state.IsHexSend;
            IsHexDisplay = state.IsHexDisplay;
            IsRtsEnabled = state.IsRtsEnabled;
            IsDtrEnabled = state.IsDtrEnabled;
            PollInterval = state.PollInterval <= 0 ? 1000 : state.PollInterval;
            EnableSendCount = state.EnableSendCount;
            SendCount = state.SendCount <= 0 ? 1 : state.SendCount;
            SendText = state.SendText ?? string.Empty;
        }

        private void ApplyHandshake()
        {
            if (!IsConnected) return;
            _session.SetHandshake(IsRtsEnabled, IsDtrEnabled);
        }

        private void OnBytesReceived(byte[] bytes) => OnReceived(bytes);

        private void OnDataSent(byte[] bytes) => OnSent(bytes);

        protected override string DecodeBytes(byte[] bytes) => Decode(bytes, receiving: false);

        protected override string DecodeReceivedBytes(byte[] bytes) => Decode(bytes, receiving: true);

        // 收发可以并发。定时发送的回显必须独立解码，不能消耗接收端留存的半个字符。
        private string Decode(byte[] bytes, bool receiving)
        {
            lock (_decodeGate)
            {
                try
                {
                    var encoding = GetEncodingCached();
                    if (!receiving) return encoding.GetString(bytes);
                    _receiveDecoder ??= new TerminalTextDecoder(encoding);
                    return _receiveDecoder.Decode(bytes);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    _receiveDecoder = null;
                    return ToolMethod.ByteArrayToHexString(bytes);
                }
            }
        }

        private void ResetReceiveDecoder()
        {
            lock (_decodeGate) _receiveDecoder = null;
        }

        protected override void OnHexDisplayChanged(bool hex) => ResetReceiveDecoder();

        private Encoding GetEncodingCached()
        {
            int idx = Math.Clamp(EncodingIndex, 0, Encodings.Length - 1);
            if (idx == _cachedEncodingIndex && _cachedEncoding is not null) return _cachedEncoding;
            _receiveDecoder = null;
            _cachedEncoding = ToolMethod.GetEncoding(ParseEncodingMode(Encodings[idx]));
            _cachedEncodingIndex = idx;
            return _cachedEncoding;
        }

        private static ToolMethod.EncodingMode ParseEncodingMode(string encoding)
        {
            return encoding switch
            {
                "UTF8" => ToolMethod.EncodingMode.UTF8,
                "ASCII" => ToolMethod.EncodingMode.ASCII,
                "GB2312" => ToolMethod.EncodingMode.GB2312,
                _ => ToolMethod.EncodingMode.Auto
            };
        }

        private void OnStatusChanged(string status)
        {
            PostStatusText(status);
        }

        private void OnConnectionStateChanged(object? sender, ConnectionEventArgs e)
        {
            DispatchConnectionEvent(() =>
            {
                switch (e.Type)
                {
                    case ConnectionEventType.Connected:
                        if (!_session.IsOpen) return;
                        Log.Append(LogKind.System, e.Message);
                        break;
                    case ConnectionEventType.Disconnected:
                        if (_session.IsOpen) return;
                        IsConnected = false;
                        CancelPolling();
                        Log.Append(LogKind.System, e.Message);
                        break;
                    case ConnectionEventType.Lost:
                        if (_session.IsOpen) return;
                        IsConnected = false;
                        CancelPolling();
                        ConnectionStatus = ConnectionStatus.Error;
                        Log.Append(LogKind.Error, e.Message);
                        RaiseFault(e.Message);
                        break;
                    case ConnectionEventType.LineDisconnect:
                        Log.Append(LogKind.Warn, e.Message);
                        break;
                    case ConnectionEventType.Error:
                        if (!IsConnected) ConnectionStatus = ConnectionStatus.Error;
                        Log.Append(LogKind.Error, e.Message);
                        break;
                }
            });
        }

        private void OnIsConnectedChanged(bool value)
        {
            OnPropertyChanged(nameof(IsActive));
            if (value)
            {
                ConnectionStatus = ConnectionStatus.Connected;
                StatusDetail = $"{SelectedPort} @ {BaudRates[Math.Clamp(BaudRateIndex, 0, BaudRates.Length - 1)]}";
                StartElapsed();
                ApplyHandshake();
            }
            else
            {
                if (ConnectionStatus != ConnectionStatus.Error)
                {
                    ConnectionStatus = ConnectionStatus.Idle;
                }
                StatusDetail = string.Empty;
                StopElapsed();
                CancelPolling();
            }
        }

        protected override void NotifyConnectionCommands()
        {
            ConnectCommand.NotifyCanExecuteChanged();
            DisconnectCommand.NotifyCanExecuteChanged();
        }

        [RelayCommand(CanExecute = nameof(CanStart), AllowConcurrentExecutions = true)]
        private async Task Connect()
        {
            if (!CanStart) return;
            if (string.IsNullOrEmpty(SelectedPort))
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get("Serial.Msg_PortNotSelected"));
                return;
            }

            if (PortConflictCheck?.Invoke(this, SelectedPort) == true)
            {
                var conflict = LocalizationRegistry.Get("Serial.Msg_PortInUseBySession", SelectedPort);
                Log.Append(LogKind.Error, conflict);
                ConnectionStatus = ConnectionStatus.Error;
                _notificationService.ShowWarn(conflict);
                return;
            }

            string port = SelectedPort;
            ResetReceiveDecoder();
            await StartConnectionAsync(_app.Preferences.ConnectionTimeoutSec, async ct =>
            {
                int baudRate = int.Parse(BaudRates[Math.Clamp(BaudRateIndex, 0, BaudRates.Length - 1)]);
                Parity parity = (Parity)ParityIndex;
                int dataBits = int.Parse(DataBitsList[Math.Clamp(DataBitsIndex, 0, DataBitsList.Length - 1)]);
                StopBits stopBits = StopBitsIndex switch
                {
                    0 => StopBits.One,
                    1 => StopBits.OnePointFive,
                    2 => StopBits.Two,
                    _ => StopBits.One
                };

                await _session.OpenAsync(port, baudRate, parity, dataBits, stopBits, ct);
                return _session.IsOpen;
            }, connected => IsConnected = connected, "Serial.Status_Timeout", "Serial.Status_ConnectFail");
        }

        [RelayCommand(CanExecute = nameof(IsStartingOrActive))]
        private void Disconnect()
        {
            CancelConnection();
            RequestTransportStop();
            IsConnected = false;
        }

        protected override async Task SendManualCoreAsync()
        {
            if (string.IsNullOrEmpty(SendText)) return;
            if (!IsConnected)
            {
                _notificationService.ShowWarn(LocalizationRegistry.Get(NotActiveMessageKey));
                return;
            }
            string encoding = Encodings[Math.Clamp(EncodingIndex, 0, Encodings.Length - 1)];
            int generation = ConnectionGeneration;
            try
            {
                await _session.SendAsync(SendText, IsHexSend, encoding, ShutdownToken);
            }
            catch (Exception ex)
            {
                ReportSendFailure(generation, "Serial.Status_SendFail", ex);
            }
        }

        protected override Func<CancellationToken, ValueTask<bool>> CreatePollingSender()
        {
            string encoding = Encodings[Math.Clamp(EncodingIndex, 0, Encodings.Length - 1)];
            string text = SendText;
            bool hex = IsHexSend;
            return async ct =>
            {
                await _session.SendAsync(text, hex, encoding, ct).ConfigureAwait(false);
                return true;
            };
        }

        [RelayCommand]
        private async Task SaveData()
        {
            await SaveSessionLogAsync(_fileDialogService, "Serial");
        }

        protected override Task StopTransportAsync() => _session.StopAsync();

        public override void Shutdown()
        {
            base.Shutdown();
            IsConnected = false;
            _session.BytesReceived -= OnBytesReceived;
            _session.DataSent -= OnDataSent;
            _session.StatusChanged -= OnStatusChanged;
            _session.ConnectionStateChanged -= OnConnectionStateChanged;
        }
    }
}
